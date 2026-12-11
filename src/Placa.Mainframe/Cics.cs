using System.Diagnostics;
using System.Threading.RateLimiting;

namespace Placa.Mainframe;

/// <summary>A transação esperou demais por uma tarefa livre do CICS (a fila de espera passou do limite).</summary>
public sealed class CicsCheio() : Exception("o CICS está no limite de tarefas, e a fila de espera também");

/// <summary>
/// O consumo de CPU do mainframe, segundo a segundo, separado em online (as transações do CICS) e lote. É dele que sai
/// a medida da conta (o MSU); aqui, em segundos de CPU por segundo, na escala da demo.
/// </summary>
public sealed class Medidor
{
    private readonly double[] _online = new double[120];
    private readonly double[] _lote = new double[120];
    private long _seg = -1;
    private readonly object _t = new();

    private static long Agora() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private void Andar(long s)
    {
        if (_seg < 0) _seg = s;
        while (_seg < s)
        {
            _seg++;
            _online[_seg % 120] = 0;
            _lote[_seg % 120] = 0;
        }
    }

    public void Somar(double cpuSegundos, bool lote)
    {
        lock (_t)
        {
            var s = Agora();
            Andar(s);
            (lote ? _lote : _online)[s % 120] += cpuSegundos;
        }
    }

    /// <summary>A média dos últimos 3 segundos completos: (online, lote).</summary>
    public (double Online, double Lote) Agora3s()
    {
        lock (_t)
        {
            var s = Agora();
            Andar(s);
            double on = 0, lo = 0;
            for (var i = 1; i <= 3; i++)
            {
                on += _online[(s - i + 120) % 120];
                lo += _lote[(s - i + 120) % 120];
            }
            return (on / 3, lo / 3);
        }
    }
}

/// <summary>O que o programa recebe ao rodar numa tarefa: o "gasto de CPU" que entra na conta.</summary>
public sealed class Contexto(Medidor medidor)
{
    public async Task Cpu(int ms)
    {
        await Task.Delay(ms);
        medidor.Somar(ms / 1000.0, lote: false);
    }
}

/// <summary>
/// O CICS do Placa: um número fixo de tarefas ao mesmo tempo (o limite de tarefas do CICS; aqui, 4, na escala da demo) e uma fila
/// de espera por ordem de chegada. Toda transação, de qualquer origem (o app, a polícia, a fila), disputa as mesmas tarefas.
/// </summary>
public sealed class Cics
{
    public const int Tarefas = 4;
    private readonly ConcurrencyLimiter _limite = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = Tarefas, QueueLimit = 5000, QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });
    private readonly string?[] _ocupadas = new string?[Tarefas];
    private readonly Dictionary<string, Estatistica> _stats = [];
    private readonly Medidor _medidor;

    public Cics(Medidor medidor) => _medidor = medidor;

    public sealed class Estatistica
    {
        public long Execucoes;
        public long Erros;
        public double EsperaTotalMs;
    }

    public async Task<T> ExecutarAsync<T>(string tran, Func<Contexto, Task<T>> programa)
    {
        var relogio = Stopwatch.StartNew();
        using var vaga = await _limite.AcquireAsync(1);
        if (!vaga.IsAcquired) throw new CicsCheio();
        var espera = relogio.Elapsed.TotalMilliseconds;
        int i;
        lock (_ocupadas)
        {
            i = Array.IndexOf(_ocupadas, null);
            if (i >= 0) _ocupadas[i] = tran;
        }
        var st = Stat(tran);
        try
        {
            var r = await programa(new Contexto(_medidor));
            Interlocked.Increment(ref st.Execucoes);
            return r;
        }
        catch
        {
            Interlocked.Increment(ref st.Erros);
            throw;
        }
        finally
        {
            lock (_ocupadas)
            {
                if (i >= 0) _ocupadas[i] = null;
                st.EsperaTotalMs += espera;
            }
        }
    }

    private Estatistica Stat(string tran)
    {
        lock (_stats)
        {
            if (!_stats.TryGetValue(tran, out var s)) _stats[tran] = s = new Estatistica();
            return s;
        }
    }

    public string?[] Ocupadas()
    {
        lock (_ocupadas) return (string?[])_ocupadas.Clone();
    }

    public long NaFila => _limite.GetStatistics()?.CurrentQueuedCount ?? 0;

    public Dictionary<string, object> Estatisticas()
    {
        lock (_stats)
            return _stats.ToDictionary(kv => kv.Key, kv => (object)new
            {
                execucoes = kv.Value.Execucoes, erros = kv.Value.Erros,
                espera_media_ms = kv.Value.Execucoes + kv.Value.Erros == 0 ? 0 : Math.Round(kv.Value.EsperaTotalMs / (kv.Value.Execucoes + kv.Value.Erros)),
            });
    }

    public void ZerarEstatisticas()
    {
        lock (_stats) _stats.Clear();
    }
}
