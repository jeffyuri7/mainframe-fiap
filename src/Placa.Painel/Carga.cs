using System.Diagnostics;
using System.Net.Http.Json;
using Placa.Plataforma;

namespace Placa.Painel;

/// <summary>Um ponto da série de um segundo: o p95 e o máximo do tempo de resposta, as consultas e as que falharam.</summary>
public sealed record Ponto(long Segundo, double P95, double Max, int N, int Erros, int AcimaDe1s);

/// <summary>Uma série por segundo, dos últimos 90 s: cada amostra é o tempo de uma chamada (ms) e se deu certo.</summary>
public sealed class Serie
{
    private readonly Dictionary<long, List<(double Ms, bool Ok)>> _s = [];

    /// <summary>A amostra entra no segundo em que a chamada começou: a consulta que esperou 8 s aparece no segundo em que foi feita.</summary>
    public void Somar(double ms, bool ok)
    {
        var seg = (long)Math.Floor((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ms) / 1000);
        lock (_s)
        {
            if (!_s.TryGetValue(seg, out var l)) _s[seg] = l = [];
            l.Add((ms, ok));
            foreach (var velho in _s.Keys.Where(k => k < seg - 90).ToList()) _s.Remove(velho);
        }
    }

    public List<Ponto> Pontos()
    {
        var agora = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_s)
            return _s.Where(kv => kv.Key < agora - 1).OrderBy(kv => kv.Key).Select(kv =>
            {
                var ms = kv.Value.Select(x => x.Ms).OrderBy(x => x).ToList();
                return new Ponto(kv.Key, Math.Round(ms[(int)Math.Ceiling(ms.Count * 0.95) - 1]), Math.Round(ms[^1]), ms.Count,
                    kv.Value.Count(x => !x.Ok), kv.Value.Count(x => x.Ms > 1000));
            }).ToList();
    }

    public void Zerar()
    {
        lock (_s) _s.Clear();
    }
}

/// <summary>
/// A polícia na blitz: 5 consultas por segundo, sempre ligada, numa placa que está no arquivo das multas de hoje (é nelas que o lote
/// segura o lock). A meta é menos de 1 s. Mede de fora, pela API do z/OS Connect.
/// </summary>
public sealed class Policia(string zosConnect)
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri(zosConnect), Timeout = TimeSpan.FromSeconds(10) };
    private readonly Serie _serie = new();
    private readonly string[] _placas = Massa.MultasDoArquivo().Select(m => m.Placa).Distinct().ToArray();
    private long _total, _erros, _lentas;

    public void Iniciar(CancellationToken parar) => _ = Task.Run(async () =>
    {
        while (!parar.IsCancellationRequested)
        {
            _ = Consultar();
            await Task.Delay(200, parar);
        }
    }, parar);

    private async Task Consultar()
    {
        var placa = _placas[Random.Shared.Next(_placas.Length)];
        var t = Stopwatch.StartNew();
        bool ok;
        try
        {
            using var r = await _http.GetAsync($"/placa/v1/veiculos/{placa}/situacao");
            ok = r.IsSuccessStatusCode;
        }
        catch { ok = false; }
        var ms = t.Elapsed.TotalMilliseconds;
        _serie.Somar(ms, ok);
        Interlocked.Increment(ref _total);
        if (!ok) Interlocked.Increment(ref _erros);
        if (ms > 1000) Interlocked.Increment(ref _lentas);
    }

    public List<Ponto> Serie() => _serie.Pontos();
    public object Resumo() => new { total = _total, erros = _erros, acima_de_1s = _lentas };

    public void Zerar()
    {
        _serie.Zerar();
        Interlocked.Exchange(ref _total, 0);
        Interlocked.Exchange(ref _erros, 0);
        Interlocked.Exchange(ref _lentas, 0);
    }
}

/// <summary>
/// O pico do licenciamento (o último dia da placa final 1, 10 vezes o normal): 20 pedidos por segundo durante 30 s. Síncrono (cada
/// pedido ocupa uma tarefa do CICS enquanto o app espera) ou pela fila (a API só entrega a mensagem; o mainframe lê no ritmo dele).
/// </summary>
public sealed class Pico(string zosConnect)
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri(zosConnect), Timeout = TimeSpan.FromSeconds(30) };
    private readonly Serie _app = new();
    private volatile bool _rodando;
    private string? _modo;
    private long _enviados, _erros;

    public const int PorSegundo = 20;
    public const int Segundos = 30;

    public bool Iniciar(bool pelaFila)
    {
        if (_rodando) return false;
        _rodando = true;
        _modo = pelaFila ? "pela fila" : "síncrono";
        Interlocked.Exchange(ref _enviados, 0);
        Interlocked.Exchange(ref _erros, 0);
        _app.Zerar();
        _ = Task.Run(async () =>
        {
            var finalUm = Enumerable.Range(0, Massa.Veiculos).Where(i => i % 10 == 1).Select(Massa.Placa).ToArray();
            var t = Stopwatch.StartNew();
            var n = 0;
            while (t.Elapsed.TotalSeconds < Segundos)
            {
                var placa = finalUm[n++ % finalUm.Length];
                _ = Enviar(placa, pelaFila);
                var alvo = n * 1000.0 / PorSegundo;
                var falta = alvo - t.Elapsed.TotalMilliseconds;
                if (falta > 0) await Task.Delay((int)falta);
            }
            _rodando = false;
        });
        return true;
    }

    private async Task Enviar(string placa, bool pelaFila)
    {
        var t = Stopwatch.StartNew();
        bool ok;
        try
        {
            using var r = await _http.PostAsJsonAsync(pelaFila ? "/placa/v1/pedidos-de-licenciamento" : "/placa/v1/licenciamentos",
                new { placa, exercicio = 2026 });
            ok = r.IsSuccessStatusCode;
        }
        catch { ok = false; }
        Interlocked.Increment(ref _enviados);
        if (!ok) Interlocked.Increment(ref _erros);
        _app.Somar(t.Elapsed.TotalMilliseconds, ok);
    }

    public object Resumo() => new { rodando = _rodando, modo = _modo, enviados = _enviados, erros = _erros, app = _app.Pontos() };

    public void Zerar()
    {
        _app.Zerar();
        _modo = null;
        Interlocked.Exchange(ref _enviados, 0);
        Interlocked.Exchange(ref _erros, 0);
    }
}

public sealed partial class Painel
{
    private Pico? _picoCampo;
    private Pico _pico => _picoCampo ??= new Pico(_end.ZosConnect);

    private object IniciarPico(bool pelaFila)
    {
        var ok = _pico.Iniciar(pelaFila);
        Log(ok ? $"o pico do licenciamento começou ({(pelaFila ? "pela fila" : "síncrono")}): {Placa.Painel.Pico.PorSegundo} por segundo, por {Placa.Painel.Pico.Segundos} s"
               : "o pico já está rodando");
        return new { ok };
    }
}
