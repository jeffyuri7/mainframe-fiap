using System.Text.Json;
using System.Text.Json.Nodes;
using Placa.Plataforma;

namespace Placa.Mainframe;

/// <summary>A configuração que o painel liga e desliga (as decisões são botões, como feature flags).</summary>
public sealed class Config
{
    /// <summary>O timeout da chamada para fora (o API requester), em ms. 0 = sem timeout (espera o tempo que for).</summary>
    public int TimeoutDoRequesterMs { get; set; }
    /// <summary>O lote das multas cai a 70% (abend SB37: acabou o espaço do arquivo de saída). Arma uma vez; dispara uma vez.</summary>
    public bool FalhaNoLote { get; set; } = true;
    /// <summary>Quanto tempo a transferência espera a resposta do cadastro nacional, e a validade do pedido na fila.</summary>
    public int ExpiracaoDoPedidoMs { get; set; } = 4000;
}

/// <summary>
/// Os "programas COBOL" do Placa, em C#: cada um recebe a COMMAREA (os bytes do copybook), faz o trabalho e grava a resposta
/// nos mesmos bytes. Não sabem quem chamou: o app pelo z/OS Connect, o adaptador à mão pelo gateway, ou a fila.
/// </summary>
public sealed class Transacoes(IDb2 db, IFila fila, Requester requester, Config config, Contadores contadores)
{
    public static readonly Copybook Deb1 = Copybook.Carregar("DEB1");
    public static readonly Copybook Pol1 = Copybook.Carregar("POL1");
    public static readonly Copybook Lic1 = Copybook.Carregar("LIC1");
    public static readonly Copybook Trf1 = Copybook.Carregar("TRF1");
    public static readonly Copybook EcvLaudo = Copybook.Carregar("ECVLAUDO");

    public static Copybook? CopybookDe(string tran) => tran switch
    {
        "DEB1" => Deb1, "POL1" => Pol1, "LIC1" => Lic1, "TRF1" => Trf1, _ => null,
    };

    /// <summary>O tempo que a consulta da polícia espera por um lock antes do −911 (encurtado para a demo).</summary>
    public static readonly TimeSpan EsperaPorLock = TimeSpan.FromSeconds(2);

    public Task<byte[]> ExecutarAsync(string tran, Contexto ctx, byte[] commarea) => tran switch
    {
        "DEB1" => Debitos(ctx, commarea),
        "POL1" => Policia(ctx, commarea),
        "LIC1" => Licenciamento(ctx, commarea),
        "TRF1" => Transferencia(ctx, commarea),
        _ => throw new ArgumentException($"transação {tran} não existe"),
    };

    private static string Texto(Copybook cb, byte[] reg, string campo)
    {
        var c = cb.Achar(campo);
        return Ebcdic.Texto(reg.AsSpan(c.Deslocamento, c.Tamanho)).Trim();
    }

    /// <summary>DEB1: os débitos do veículo (até 5), com o valor em COMP-3 e o sinal (o crédito é negativo).</summary>
    private async Task<byte[]> Debitos(Contexto ctx, byte[] reg)
    {
        await ctx.Cpu(15);
        var placa = Texto(Deb1, reg, "DEB1-PLACA");
        var v = await db.VeiculoAsync(placa);
        var resp = new JsonObject { ["retorno"] = v is null ? 1 : 0 };   // 01: a placa não existe (um código de negócio, não HTTP)
        if (v is not null)
        {
            var debitos = (await db.DebitosAsync(placa)).Take(5).ToList();
            resp["renavam"] = long.Parse(v.Renavam, System.Globalization.CultureInfo.InvariantCulture);
            resp["proprietario"] = v.Proprietario;
            resp["qtd_debitos"] = debitos.Count;
            resp["debito"] = new JsonArray(debitos.Select(d => (JsonNode)new JsonObject
            {
                ["tipo"] = d.Tipo, ["exercicio"] = d.Exercicio, ["valor"] = d.Valor, ["vencimento"] = d.Vencimento,
            }).ToArray());
        }
        return Deb1.DeJson(resp, reg, "DEB1-RESPOSTA");
    }

    /// <summary>POL1: a consulta da blitz. Lê com espera de lock (como o Db2 com cursor stability).</summary>
    private async Task<byte[]> Policia(Contexto ctx, byte[] reg)
    {
        await ctx.Cpu(8);
        var placa = Texto(Pol1, reg, "POL1-PLACA");
        JsonObject resp;
        try
        {
            var s = await db.ConsultaDaPoliciaAsync(placa, EsperaPorLock);
            resp = s is null
                ? new JsonObject { ["retorno"] = 1 }        // 01: a placa não existe
                : new JsonObject
                {
                    ["retorno"] = 0, ["situacao"] = s.Situacao, ["licenciado_ate"] = s.LicenciadoAte, ["pontos"] = Math.Min(999, s.Pontos),
                    ["multas_abertas"] = s.MultasAbertas,
                };
        }
        catch (TimeoutDeLock)
        {
            resp = new JsonObject { ["retorno"] = 91, ["situacao"] = "SQLCODE -911 (LOCK)" };   // 91: o código de retorno do programa
        }
        return Pol1.DeJson(resp, reg, "POL1-RESPOSTA");
    }

    /// <summary>LIC1: o licenciamento. A transação mais cara do Placa (calcula a taxa e grava).</summary>
    private async Task<byte[]> Licenciamento(Contexto ctx, byte[] reg)
    {
        await ctx.Cpu(250);
        var placa = Texto(Lic1, reg, "LIC1-PLACA");
        var exercicio = int.Parse(Texto(Lic1, reg, "LIC1-EXERCICIO"), System.Globalization.CultureInfo.InvariantCulture);
        var protocolo = Massa.Protocolo("LIC");
        await db.LicenciarAsync(placa, exercicio, protocolo);
        contadores.Somar("licenciamentos");
        return Lic1.DeJson(new JsonObject { ["retorno"] = 0, ["protocolo"] = protocolo, ["taxa"] = 160.22m }, reg, "LIC1-RESPOSTA");
    }

    /// <summary>
    /// TRF1: a transferência. (1) Pede o laudo da vistoria à ECV, pelo API requester: a tarefa do CICS fica presa enquanto espera.
    /// (2) Pergunta ao cadastro nacional por mensagem: põe o pedido com a fila de resposta e a validade, grava a transferência
    /// como "aguardando" e termina; a resposta chega depois, numa outra transação (TRF2), achada pelo CorrelId.
    /// </summary>
    private async Task<byte[]> Transferencia(Contexto ctx, byte[] reg)
    {
        await ctx.Cpu(20);
        var placa = Texto(Trf1, reg, "TRF1-PLACA");
        byte[] laudo;
        try
        {
            laudo = await requester.ChamarAsync($"/vistorias/{placa}", EcvLaudo, config.TimeoutDoRequesterMs);
        }
        catch (TimeoutException)
        {
            contadores.Somar("transferencias_sem_vistoria");
            await db.NovaTransferenciaAsync(placa, "PENDENTE: VISTORIA NAO RESPONDEU", null, null);
            return Trf1.DeJson(new JsonObject { ["retorno"] = 8, ["situacao"] = "PENDENTE: VISTORIA NAO RESPONDEU" }, reg, "TRF1-RESPOSTA");
        }
        var numeroDoLaudo = Ebcdic.Texto(laudo.AsSpan(EcvLaudo.Achar("ECV-LAUDO-NUMERO").Deslocamento, 12)).Trim();
        var pedido = Mensagem.Nova(JsonSerializer.Serialize(new { placa, laudo = numeroDoLaudo }), replyTo: Filas.RespostaCadNac,
            expira: TimeSpan.FromMilliseconds(config.ExpiracaoDoPedidoMs));
        // no CICS, a gravação no Db2 e o MQPUT ficam na mesma unidade de trabalho (o syncpoint); aqui, em sequência (veja o README)
        await db.NovaTransferenciaAsync(placa, "AGUARDANDO CADASTRO NACIONAL", numeroDoLaudo, pedido.MsgId);
        await fila.PutAsync(Filas.PedidoCadNac, pedido);
        contadores.Somar("transferencias_enviadas");
        return Trf1.DeJson(new JsonObject
        {
            ["retorno"] = 0, ["situacao"] = "AGUARDANDO CADASTRO NACIONAL", ["protocolo"] = pedido.MsgId[..12],
        }, reg, "TRF1-RESPOSTA");
    }

    /// <summary>TRF2: a resposta do cadastro nacional, achada pelo CorrelId (o MsgId do pedido).</summary>
    public async Task RespostaDoCadastroNacional(Contexto ctx, Mensagem m)
    {
        await ctx.Cpu(10);
        var antes = m.CorrelId is null ? null : await db.ResponderTransferenciaAsync(m.CorrelId, "CONCLUIDA");
        if (antes is not null && antes.StartsWith("AGUARDANDO", StringComparison.Ordinal)) contadores.Somar("transferencias_concluidas");
        else contadores.Somar("respostas_orfas");      // ninguém esperava mais: a transferência já tinha desistido
    }

    /// <summary>O licenciamento que veio pela fila: a mesma transação LIC1, chamada pelo leitor da fila.</summary>
    public async Task LicenciamentoDaFila(Contexto ctx, Mensagem m)
    {
        var p = JsonSerializer.Deserialize<JsonObject>(m.Corpo)!;
        var reg = Lic1.DeJson(new JsonObject { ["placa"] = p["placa"]!.GetValue<string>(), ["exercicio"] = p["exercicio"]!.GetValue<int>() },
            null, "LIC1-PEDIDO");
        await Licenciamento(ctx, reg);
        contadores.Somar("licenciamentos_da_fila");
    }
}

/// <summary>Os contadores do mainframe que o painel mostra.</summary>
public sealed class Contadores
{
    private readonly Dictionary<string, long> _c = [];
    public void Somar(string nome, long n = 1)
    {
        lock (_c) _c[nome] = _c.GetValueOrDefault(nome) + n;
    }
    public Dictionary<string, long> Todos()
    {
        lock (_c) return new Dictionary<string, long>(_c);
    }
    public void Zerar()
    {
        lock (_c) _c.Clear();
    }
}

/// <summary>
/// O API requester do z/OS Connect, simulado: o programa pede uma API de fora; o requester faz a chamada HTTP, recebe o JSON e o
/// devolve em bytes, no copybook gerado a partir do OpenAPI da API de fora. Enquanto espera, a tarefa do CICS fica presa.
/// </summary>
public sealed class Requester(HttpClient http)
{
    public async Task<byte[]> ChamarAsync(string caminho, Copybook resposta, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs > 0 ? timeoutMs : 120_000);
        try
        {
            var json = await http.GetFromJsonAsync<JsonObject>(caminho, cts.Token)
                       ?? throw new InvalidOperationException("resposta vazia da API de fora");
            return resposta.DeJson(json);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"a API de fora não respondeu em {timeoutMs} ms");
        }
    }
}
