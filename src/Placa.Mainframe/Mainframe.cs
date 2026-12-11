using System.Net;
using System.Text.Json;
using Placa.Plataforma;

namespace Placa.Mainframe;

/// <summary>
/// O mainframe simulado do Placa, num processo só: o CICS (as tarefas e as transações), o Db2, o z/OS Connect (as APIs), o gateway
/// da COMMAREA crua, o z/OSMF (os jobs e os data sets), o JES e os leitores das filas. O painel liga as decisões pela porta de gestão.
/// </summary>
public sealed class Mainframe
{
    public required IDb2 Db { get; init; }
    public required IFila Fila { get; init; }
    public required Cics Cics { get; init; }
    public required Medidor Medidor { get; init; }
    public required Transacoes Transacoes { get; init; }
    public required Jes Jes { get; init; }
    public required ProgramasDoLote Lote { get; init; }
    public required Config Config { get; init; }
    public required Contadores Contadores { get; init; }

    /// <summary>Os leitores da fila do licenciamento: 2 tarefas (das 4 do CICS), o ritmo do mainframe.</summary>
    public const int LeitoresDoLicenciamento = 2;

    public static Mainframe Criar(IDb2 db, IFila fila, string urlDaEcv)
    {
        var medidor = new Medidor();
        var config = new Config();
        var contadores = new Contadores();
        var requester = new Requester(new HttpClient { BaseAddress = new Uri(urlDaEcv), Timeout = Timeout.InfiniteTimeSpan });
        var programas = new ProgramasDoLote(db, config, medidor);
        return new Mainframe
        {
            Db = db, Fila = fila, Cics = new Cics(medidor), Medidor = medidor, Config = config, Contadores = contadores,
            Transacoes = new Transacoes(db, fila, requester, config, contadores), Lote = programas, Jes = new Jes(programas),
        };
    }

    /// <summary>Os trabalhos de fundo: os leitores das filas e a varredura das transferências que ninguém respondeu.</summary>
    public void Iniciar(CancellationToken parar)
    {
        _ = Fila.ConsumirAsync(Filas.Licenciamento, LeitoresDoLicenciamento,
            m => Cics.ExecutarAsync("LIC1", ctx => Ok(Transacoes.LicenciamentoDaFila(ctx, m))), parar);
        _ = Fila.ConsumirAsync(Filas.RespostaCadNac, 1,
            m => Cics.ExecutarAsync("TRF2", ctx => Ok(Transacoes.RespostaDoCadastroNacional(ctx, m))), parar);
        _ = Task.Run(async () =>
        {
            while (!parar.IsCancellationRequested)
            {
                try
                {
                    var n = await Db.ExpirarTransferenciasAsync(DateTimeOffset.UtcNow.AddMilliseconds(-(Config.ExpiracaoDoPedidoMs + 1000)),
                        "SEM RESPOSTA: REENVIAR");
                    if (n > 0) Contadores.Somar("transferencias_sem_resposta", n);
                }
                catch { /* o banco piscou: tenta no próximo segundo */ }
                await Task.Delay(1000, parar);
            }
        }, parar);
    }

    private static async Task<bool> Ok(Task t)
    {
        await t;
        return true;
    }

    public async Task ZerarAsync()
    {
        await Db.ZerarAsync();
        await Fila.LimparAsync();
        Jes.Zerar();
        Lote.Zerar();
        Contadores.Zerar();
        Cics.ZerarEstatisticas();
        Config.FalhaNoLote = true;
        Config.TimeoutDoRequesterMs = 0;
    }

    public async Task<object> EstadoAsync()
    {
        var (online, lote) = Medidor.Agora3s();
        var profundidade = new Dictionary<string, int>();
        foreach (var f in Filas.Todas)
        {
            try { profundidade[f] = await Fila.ProfundidadeAsync(f); } catch { profundidade[f] = -1; }
        }
        int expiradas;
        try { expiradas = await Fila.ExpiradasAsync(); } catch { expiradas = -1; }
        var ultimo = Jes.Ultimo;
        var est = Lote.Estado;
        return new
        {
            tarefas = Cics.Ocupadas(), na_fila_do_cics = Cics.NaFila, transacoes = Cics.Estatisticas(),
            cpu = new { online = Math.Round(online, 2), lote = Math.Round(lote, 2) },
            filas = profundidade, expiradas, contadores = Contadores.Todos(),
            config = new { timeout_do_requester_ms = Config.TimeoutDoRequesterMs, falha_no_lote = Config.FalhaNoLote, expiracao_ms = Config.ExpiracaoDoPedidoMs },
            job = ultimo is null ? null : new { nome = ultimo.Nome, id = ultimo.Id, status = ultimo.Status, retcode = ultimo.Retcode, passo = ultimo.PassoAtual },
            lote = new
            {
                total = est.Total, processados = est.Processados, ultimo_commit = est.UltimoCommit, commits = est.Commits,
                linhas_presas = est.LinhasPresas, recomecou_depois_de = est.RecomecouDepoisDe, modo = est.Modo, rodando = est.Rodando,
                hora = Jes.Relogio.Texto, estourou = Jes.Relogio.Hora > Jes.Relogio.Limite,
            },
            transferencias = await Db.TransferenciasAsync(6),
        };
    }

    public sealed record MudarConfig(int? TimeoutDoRequesterMs, bool? FalhaNoLote, int? ExpiracaoMs);

    /// <summary>A aplicação web do mainframe: as quatro portas (z/OS Connect, z/OSMF, gateway, gestão) num Kestrel só.</summary>
    public WebApplication CriarWeb(string host)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            o.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString;
            o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        });
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        builder.WebHost.ConfigureKestrel(k =>
        {
            foreach (var p in new[] { Portas.ZosConnect, Portas.Zosmf, Portas.Gateway, Portas.Gestao })
                k.Listen(IPAddress.Parse(host), p);
        });
        var app = builder.Build();
        ZosConnect.Mapear(app, Cics, Transacoes, Fila, Contadores);
        Gateway.Mapear(app, Cics, Transacoes);
        Zosmf.Mapear(app, Jes);
        var gestao = $"*:{Portas.Gestao}";
        app.MapGet("/gestao/estado", async () => Results.Json(await EstadoAsync(), Json.Opcoes)).RequireHost(gestao);
        app.MapPost("/gestao/config", (MudarConfig m) =>
        {
            if (m.TimeoutDoRequesterMs is { } t) Config.TimeoutDoRequesterMs = t;
            if (m.FalhaNoLote is { } f) Config.FalhaNoLote = f;
            if (m.ExpiracaoMs is { } e) Config.ExpiracaoDoPedidoMs = e;
            return Results.Ok();
        }).RequireHost(gestao);
        app.MapPost("/gestao/zerar", async () =>
        {
            await ZerarAsync();
            return Results.Ok();
        }).RequireHost(gestao);
        app.MapGet("/", () => Results.Text("o mainframe simulado do Placa: z/OS Connect em :18481, z/OSMF em :18482")).RequireHost($"*:{Portas.ZosConnect}");
        return app;
    }
}
