using System.Net;
using System.Text.Json;
using Placa.Plataforma;

namespace Placa.Externos;

/// <summary>
/// O que fica fora do mainframe e não é do Placa:
/// a ECV (a empresa credenciada de vistoria), uma API REST que o mainframe chama pelo API requester;
/// e o cadastro nacional, que só conversa por mensagens: lê o pedido em CADNAC.PEDIDO e responde na fila que o pedido indicou
/// (o ReplyToQ), com o CorrelId igual ao MsgId do pedido. Os dois têm um atraso que o painel muda (para ficarem lentos).
/// </summary>
public sealed class Externos(IFila fila)
{
    public int AtrasoDaEcvMs { get; set; } = 150;
    public int AtrasoDoCadastroMs { get; set; } = 300;
    private long _respondidos;

    public void Iniciar(CancellationToken parar) =>
        _ = fila.ConsumirAsync(Filas.PedidoCadNac, 1, async m =>
        {
            await Task.Delay(AtrasoDoCadastroMs, parar);
            var pedido = JsonSerializer.Deserialize<JsonElement>(m.Corpo);
            var resposta = Mensagem.Nova(JsonSerializer.Serialize(new
            {
                placa = pedido.GetProperty("placa").GetString(), situacao = "SEM RESTRICAO NACIONAL",
            }), correlId: m.MsgId, expira: TimeSpan.FromSeconds(30));
            if (m.ReplyTo is { Length: > 0 } fila_) await fila.PutAsync(fila_, resposta);
            Interlocked.Increment(ref _respondidos);
        }, parar);

    public sealed record MudarAtrasos(int? Ecv, int? Cadastro);

    public WebApplication CriarWeb(string host)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(host), Portas.Externos));
        var app = builder.Build();
        // a API da ECV: o laudo da vistoria (os nomes dos campos são os do copybook ECVLAUDO, que o requester gera do OpenAPI dela)
        app.MapGet("/vistorias/{placa}", async (string placa, CancellationToken ct) =>
        {
            await Task.Delay(AtrasoDaEcvMs, ct);
            return Results.Json(new
            {
                placa, laudo_numero = $"ECV{Random.Shared.Next(1_000_000_000):000000000}", aprovado = "S", data = 20261203,
            });
        });
        app.MapGet("/gestao/estado", () => Results.Json(new { atraso_da_ecv_ms = AtrasoDaEcvMs, atraso_do_cadastro_ms = AtrasoDoCadastroMs, respondidos = _respondidos }));
        app.MapPost("/gestao/atrasos", (MudarAtrasos m) =>
        {
            if (m.Ecv is { } e) AtrasoDaEcvMs = e;
            if (m.Cadastro is { } c) AtrasoDoCadastroMs = c;
            return Results.Ok();
        });
        return app;
    }
}
