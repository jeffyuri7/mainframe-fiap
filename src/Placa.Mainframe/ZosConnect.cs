using System.Text.Json;
using System.Text.Json.Nodes;
using Placa.Plataforma;

namespace Placa.Mainframe;

/// <summary>
/// O z/OS Connect simulado, nos dois sentidos.
/// API provider: o programa do CICS vira uma API REST; o JSON do pedido vira os bytes da COMMAREA e a resposta volta em JSON,
/// pelo mapeamento gerado do copybook (o contrato da API, o OpenAPI, também sai do copybook).
/// API requester: o programa COBOL chama uma API de fora (a vistoria da ECV, na classe Requester).
/// Também põe na fila (o pedido de licenciamento): a API que só entrega a mensagem e responde 202.
/// </summary>
public static class ZosConnect
{
    public static void Mapear(WebApplication app, Cics cics, Transacoes tr, IFila fila, Contadores contadores)
    {
        var porta = $"*:{Portas.ZosConnect}";

        async Task<IResult> Chamar(string tran, JsonObject pedido, string grupoPedido, string grupoResposta, Func<JsonObject, IResult> montar)
        {
            var cb = Transacoes.CopybookDe(tran)!;
            var reg = cb.DeJson(pedido, null, grupoPedido);
            try
            {
                var resp = await cics.ExecutarAsync(tran, ctx => tr.ExecutarAsync(tran, ctx, reg));
                return montar(cb.ParaJson(resp, grupoResposta));
            }
            catch (CicsCheio e) { return Results.Json(new { erro = e.Message }, statusCode: 503); }
            catch (DadoInvalido e) { return Results.Json(new { erro = e.Message }, statusCode: 500); }
        }

        app.MapGet("/placa/v1/veiculos/{placa}/debitos", (string placa) =>
                Chamar("DEB1", new JsonObject { ["placa"] = Massa.Normalizar(placa) }, "DEB1-PEDIDO", "DEB1-RESPOSTA", j =>
                {
                    // as regras de resposta da API: o retorno do programa decide o status; o corpo do erro é texto fixo do mapeamento
                    var r = RegrasDeResposta.Escolher(RegrasDeResposta.Deb1, j["retorno"]!.GetValue<long>());
                    return r.Erro is null
                        ? Results.Json(Sem(j, "retorno"), Json.Opcoes, statusCode: r.Status)
                        : Results.Json(new { erro = r.Erro }, Json.Opcoes, statusCode: r.Status);
                }))
            .RequireHost(porta);

        app.MapGet("/placa/v1/veiculos/{placa}/situacao", (string placa) =>
                Chamar("POL1", new JsonObject { ["placa"] = Massa.Normalizar(placa) }, "POL1-PEDIDO", "POL1-RESPOSTA", j =>
                    j["retorno"]!.GetValue<long>() switch
                    {
                        0 => Results.Json(Sem(j, "retorno"), Json.Opcoes),
                        91 => Results.Json(new { erro = "o Db2 não respondeu a tempo: SQLCODE -911 (timeout de lock)" }, statusCode: 503),
                        _ => Results.NotFound(new { erro = "placa não encontrada" }),
                    }))
            .RequireHost(porta);

        app.MapPost("/placa/v1/licenciamentos", (PedidoDeLicenciamento p) =>
                Chamar("LIC1", new JsonObject { ["placa"] = Massa.Normalizar(p.Placa), ["exercicio"] = p.Exercicio }, "LIC1-PEDIDO", "LIC1-RESPOSTA",
                    j => Results.Json(Sem(j, "retorno"), Json.Opcoes)))
            .RequireHost(porta);

        // o mesmo pedido, pela fila: a API só põe a mensagem (persistente) e devolve 202; o mainframe lê no ritmo dele
        app.MapPost("/placa/v1/pedidos-de-licenciamento", async (PedidoDeLicenciamento p) =>
            {
                var m = Mensagem.Nova(JsonSerializer.Serialize(new { placa = Massa.Normalizar(p.Placa), exercicio = p.Exercicio }));
                await fila.PutAsync(Filas.Licenciamento, m);
                contadores.Somar("licenciamentos_na_fila");
                return Results.Json(new { situacao = "RECEBIDO", msg_id = m.MsgId, fila = Filas.Licenciamento }, Json.Opcoes, statusCode: 202);
            })
            .RequireHost(porta);

        app.MapPost("/placa/v1/transferencias", (PedidoDeTransferencia p) =>
                Chamar("TRF1", new JsonObject { ["placa"] = Massa.Normalizar(p.Placa), ["cpf_comprador"] = p.CpfComprador }, "TRF1-PEDIDO", "TRF1-RESPOSTA",
                    j => Results.Json(Sem(j, "retorno"), Json.Opcoes, statusCode: j["retorno"]!.GetValue<long>() == 0 ? 202 : 200)))
            .RequireHost(porta);

        app.MapGet("/placa/openapi.json", () => Results.Json(OpenApi(), Json.Opcoes)).RequireHost(porta);
        app.MapGet("/placa/copybooks/{nome}", (string nome) =>
        {
            try { return Results.Text(Copybook.Carregar(nome.ToUpperInvariant()).Fonte, "text/plain; charset=utf-8"); }
            catch (InvalidOperationException) { return Results.NotFound(); }
        }).RequireHost(porta);
    }

    private static JsonObject Sem(JsonObject j, string campo)
    {
        var c = (JsonObject)j.DeepClone();
        c.Remove(campo);
        return c;
    }

    public sealed record PedidoDeLicenciamento(string Placa, int Exercicio);
    public sealed record PedidoDeTransferencia(string Placa, long CpfComprador);

    /// <summary>O contrato das APIs (OpenAPI 3.0): os esquemas saem dos copybooks.</summary>
    public static JsonObject OpenApi()
    {
        JsonObject Op(string resumo, string tran, string esquema, string? corpo = null, int status = 200)
        {
            var op = new JsonObject
            {
                ["summary"] = resumo,
                ["description"] = $"Transação {tran} do CICS. O esquema foi gerado do copybook {tran}.",
                ["responses"] = new JsonObject
                {
                    [status.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["description"] = "ok",
                        ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = $"#/components/schemas/{esquema}" } } },
                    },
                },
            };
            if (corpo is not null)
                op["requestBody"] = new JsonObject
                {
                    ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = $"#/components/schemas/{corpo}" } } },
                };
            return op;
        }

        var placa = new JsonArray(new JsonObject { ["name"] = "placa", ["in"] = "path", ["required"] = true, ["schema"] = new JsonObject { ["type"] = "string" } });
        // as respostas de erro dos débitos saem das regras de resposta (o retorno do programa → o status; o corpo é texto fixo)
        var debitos = Op("Os débitos do veículo", "DEB1", "Debitos");
        foreach (var r in RegrasDeResposta.Deb1.Where(r => r.Erro is not null))
            ((JsonObject)debitos["responses"]!)[r.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["description"] = r.Valor is { } v ? $"{r.Campo} = {v:00}: {r.Erro}" : $"qualquer outro {r.Campo}: {r.Erro}",
                ["content"] = new JsonObject
                {
                    ["application/json"] = new JsonObject
                    {
                        ["schema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["erro"] = new JsonObject { ["type"] = "string" } } },
                    },
                },
            };
        return new JsonObject
        {
            ["openapi"] = "3.0.3",
            ["info"] = new JsonObject { ["title"] = "Placa · as APIs sobre os programas do CICS (z/OS Connect simulado)", ["version"] = "1.0" },
            ["paths"] = new JsonObject
            {
                ["/placa/v1/veiculos/{placa}/debitos"] = new JsonObject { ["parameters"] = placa.DeepClone(), ["get"] = debitos },
                ["/placa/v1/veiculos/{placa}/situacao"] = new JsonObject { ["parameters"] = placa.DeepClone(), ["get"] = Op("A consulta da polícia", "POL1", "Situacao") },
                ["/placa/v1/licenciamentos"] = new JsonObject { ["post"] = Op("O licenciamento (síncrono)", "LIC1", "Licenciamento", "PedidoDeLicenciamento") },
                ["/placa/v1/transferencias"] = new JsonObject { ["post"] = Op("A transferência", "TRF1", "Transferencia", "PedidoDeTransferencia", 202) },
            },
            ["components"] = new JsonObject
            {
                ["schemas"] = new JsonObject
                {
                    ["Debitos"] = Transacoes.Deb1.Esquema("DEB1-RESPOSTA"),
                    ["Situacao"] = Transacoes.Pol1.Esquema("POL1-RESPOSTA"),
                    ["Licenciamento"] = Transacoes.Lic1.Esquema("LIC1-RESPOSTA"),
                    ["PedidoDeLicenciamento"] = Transacoes.Lic1.Esquema("LIC1-PEDIDO"),
                    ["Transferencia"] = Transacoes.Trf1.Esquema("TRF1-RESPOSTA"),
                    ["PedidoDeTransferencia"] = Transacoes.Trf1.Esquema("TRF1-PEDIDO"),
                },
            },
        };
    }
}

/// <summary>
/// O gateway de transações: manda e recebe a COMMAREA crua, em bytes (como uma integração feita à mão, pelo CICS Transaction
/// Gateway ou por socket). Quem chama precisa conhecer o copybook e o EBCDIC. O painel o usa no ao vivo 3.5 para mostrar a
/// COMMAREA por dentro, ao lado do JSON do z/OS Connect.
/// </summary>
public static class Gateway
{
    public static void Mapear(WebApplication app, Cics cics, Transacoes tr)
    {
        app.MapPost("/cics/{tran}", async (string tran, HttpRequest req) =>
        {
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms);
            var cb = Transacoes.CopybookDe(tran.ToUpperInvariant());
            if (cb is null) return Results.NotFound();
            var reg = new byte[cb.Tamanho];
            var entrada = ms.ToArray();
            Array.Fill(reg, (byte)0x40);
            entrada.AsSpan(0, Math.Min(entrada.Length, reg.Length)).CopyTo(reg);
            var resp = await cics.ExecutarAsync(tran.ToUpperInvariant(), ctx => tr.ExecutarAsync(tran.ToUpperInvariant(), ctx, reg));
            return Results.Bytes(resp, "application/octet-stream");
        }).RequireHost($"*:{Portas.Gateway}");
    }
}
