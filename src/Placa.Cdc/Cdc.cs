using System.Net;
using Placa.Plataforma;

namespace Placa.Cdc;

/// <summary>
/// O CDC (change data capture): lê o log do "Db2" (as transações confirmadas, não as tabelas) e aplica cada transação na cópia de
/// leitura, na ordem. A cópia fica atrás do "Db2" pelo atraso configurado (3 s por padrão): o que uma ferramenta de CDC de
/// verdade leva para capturar, mandar pela rede e aplicar, aqui deixado visível de propósito, para o app ler o dado de antes.
/// </summary>
public sealed class Cdc(ILogDoDb2 log, ICopia copia, int atrasoMs, string origem)
{
    private readonly object _trava = new();
    private readonly Queue<TransacaoDoLog> _aCaminho = new();
    private long _aplicadas, _mudancasAplicadas, _lidas;
    private DateTimeOffset? _ultimaAplicada;
    private string? _erro;
    private bool _pronto;

    public int AtrasoMs { get; set; } = atrasoMs;
    public ICopia Copia => copia;

    /// <summary>Lê o log e aplica o que já passou do atraso, a cada 100 ms. Se a origem cair, prepara tudo de novo (o slot e a foto).</summary>
    public async Task RodarAsync(CancellationToken parar)
    {
        while (!parar.IsCancellationRequested)
        {
            try
            {
                if (!_pronto)
                {
                    var foto = await log.PrepararAsync();
                    await copia.RecarregarAsync(foto);
                    lock (_trava)
                    {
                        _aCaminho.Clear();
                        _pronto = true;
                        _erro = null;
                    }
                    Console.WriteLine($"CDC: carga inicial da cópia com {foto.Count} linhas; lendo o log ({origem}), atraso de {AtrasoMs} ms");
                }
                var novas = await log.LerAsync();
                lock (_trava)
                    foreach (var t in novas)
                    {
                        _aCaminho.Enqueue(t with { Mudancas = Compactar(t.Mudancas) });
                        _lidas++;
                    }
                while (Proxima() is { } t)
                {
                    await copia.AplicarAsync(t.Mudancas);
                    lock (_trava)
                    {
                        _aCaminho.Dequeue();
                        _aplicadas++;
                        _mudancasAplicadas += t.Mudancas.Count;
                        _ultimaAplicada = DateTimeOffset.UtcNow;
                    }
                }
                _erro = null;
            }
            catch (Exception e) when (!parar.IsCancellationRequested)
            {
                _erro = $"{e.GetType().Name}: {e.Message}";
                _pronto = false;
                await Task.Delay(1000, parar).ContinueWith(_ => { });
            }
            await Task.Delay(100, parar).ContinueWith(_ => { });
        }
    }

    private TransacaoDoLog? Proxima()
    {
        lock (_trava)
            return _aCaminho.TryPeek(out var t) && DateTimeOffset.UtcNow >= t.Quando.AddMilliseconds(AtrasoMs) ? t : null;
    }

    /// <summary>
    /// Numa transação grande (o commit do lote mexe na mesma linha muitas vezes), basta a última imagem de cada linha: o resultado na
    /// cópia é o mesmo e a aplicação fica menor. O TRUNCATE separa os trechos (o que veio antes dele não pode passar para depois).
    /// </summary>
    public static IReadOnlyList<Mudanca> Compactar(IReadOnlyList<Mudanca> mudancas)
    {
        var saida = new List<Mudanca>(mudancas.Count);
        var trecho = new Dictionary<(string, string), int>();
        foreach (var m in mudancas)
        {
            if (m.Op == 'T')
            {
                trecho.Clear();
                saida.Add(m);
                continue;
            }
            var chave = (m.Tabela, m.Tabela == "veiculos" ? Tabelas.Txt(m.Colunas, "placa") : Tabelas.Txt(m.Colunas, "id"));
            if (trecho.TryGetValue(chave, out var i)) saida[i] = null!;
            trecho[chave] = saida.Count;
            saida.Add(m);
        }
        return saida.Where(m => m is not null).ToList();
    }

    public object Estado()
    {
        lock (_trava)
        {
            var maisAntiga = _aCaminho.Count > 0 ? _aCaminho.Peek().Quando : (DateTimeOffset?)null;
            return new
            {
                origem, pronto = _pronto, atraso_configurado_ms = AtrasoMs, transacoes_a_caminho = _aCaminho.Count,
                mudancas_a_caminho = _aCaminho.Sum(t => t.Mudancas.Count),
                atras_ms = maisAntiga is { } q ? (int)(DateTimeOffset.UtcNow - q).TotalMilliseconds : 0,
                transacoes_lidas = _lidas, transacoes_aplicadas = _aplicadas, mudancas_aplicadas = _mudancasAplicadas,
                ultima_aplicada = _ultimaAplicada?.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                erro = _erro,
            };
        }
    }

    private int AtrasMs()
    {
        lock (_trava) return _aCaminho.Count > 0 ? (int)(DateTimeOffset.UtcNow - _aCaminho.Peek().Quando).TotalMilliseconds : 0;
    }

    /// <summary>
    /// A leitura do app pela cópia (fora do CICS: não ocupa tarefa nem MSU) e a gestão do CDC. O mesmo JSON da API do z/OS Connect
    /// para os débitos, mais a situação do veículo e o quanto a cópia está atrás do "Db2" agora.
    /// </summary>
    public WebApplication CriarWeb(string host)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(host), Portas.Cdc));
        var app = builder.Build();
        app.MapGet("/app/v1/veiculos/{placa}", async (string placa) =>
        {
            var lido = await copia.LerAsync(Massa.Normalizar(placa));
            if (lido is null) return Results.Json(new { erro = $"placa {placa} não encontrada na cópia" }, Json.Opcoes, statusCode: 404);
            var v = lido.Veiculo;
            return Results.Json(new
            {
                placa = v.Placa, situacao = v.Situacao, licenciado_ate = v.LicenciadoAte, pontos = v.Pontos, multas_abertas = v.MultasAbertas,
                debitos = lido.Debitos.Select(d => new { tipo = d.Tipo, exercicio = d.Exercicio, valor = d.Valor, vencimento = d.Vencimento }),
                total = lido.Debitos.Sum(d => d.Valor), lido_de = "cópia de leitura (fora do CICS)", copia_atras_ms = AtrasMs(),
            }, Json.Opcoes);
        });
        app.MapGet("/gestao/estado", () => Results.Json(Estado(), Json.Opcoes));
        app.MapPost("/gestao/atraso", (MudarAtraso m) =>
        {
            AtrasoMs = Math.Clamp(m.Ms, 0, 60_000);
            return Results.Ok();
        });
        return app;
    }

    public sealed record MudarAtraso(int Ms);
}
