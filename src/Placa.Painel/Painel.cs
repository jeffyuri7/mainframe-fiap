using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Placa.Plataforma;

namespace Placa.Painel;

/// <summary>Os endereços do mainframe simulado, dos externos e do CDC (a leitura pela cópia), como o painel os vê.</summary>
public sealed record Enderecos(string ZosConnect, string Zosmf, string Gateway, string Gestao, string Externos, string Cdc, string? TelaDaFila);

/// <summary>
/// O painel faz o papel de quem está fora do mainframe: o app do cidadão, a polícia na blitz, o orquestrador do lote (que fala com
/// o z/OSMF) e as prefeituras (que mandam o arquivo). Mede como um cliente mede, de fora, e liga as decisões por botões.
/// </summary>
public sealed partial class Painel
{
    private readonly Enderecos _end;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string _modo;
    private readonly List<string> _log = [];
    private readonly Policia _policia;

    public Painel(Enderecos end, string modo)
    {
        _end = end;
        _modo = modo;
        _policia = new Policia(end.ZosConnect);
    }

    public void Iniciar(CancellationToken parar) => _policia.Iniciar(parar);

    private void Log(string txt)
    {
        lock (_log)
        {
            _log.Add($"{Br.Hora()}  {txt}");
            if (_log.Count > 80) _log.RemoveAt(0);
        }
    }

    /// <summary>Uma chamada REST, registrada no log do painel (o método, o caminho, o status e o tempo).</summary>
    private async Task<(int Status, string Corpo, double Ms)> Rest(HttpMethod metodo, string url, HttpContent? corpo = null, bool zosmf = false)
    {
        using var req = new HttpRequestMessage(metodo, url) { Content = corpo };
        if (zosmf) req.Headers.Add("X-CSRF-ZOSMF-HEADER", "placa");
        var t = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req);
            var txt = await resp.Content.ReadAsStringAsync();
            var ms = t.Elapsed.TotalMilliseconds;
            Log($"{metodo,-6} {new Uri(url).PathAndQuery} → {(int)resp.StatusCode} ({ms:F0} ms)");
            return ((int)resp.StatusCode, txt, ms);
        }
        catch (Exception e)
        {
            Log($"{metodo,-6} {new Uri(url).PathAndQuery} → falhou: {e.GetType().Name}");
            return (0, e.Message, t.Elapsed.TotalMilliseconds);
        }
    }

    public async Task<object> Estado()
    {
        object? mf = null, ext = null;
        try { mf = await _http.GetFromJsonAsync<JsonElement>(_end.Gestao + "/gestao/estado"); } catch { /* o mainframe ainda não subiu */ }
        try { ext = await _http.GetFromJsonAsync<JsonElement>(_end.Externos + "/gestao/estado"); } catch { }
        object? cdc = null;
        try { cdc = await _http.GetFromJsonAsync<JsonElement>(_end.Cdc + "/gestao/estado"); } catch { /* o CDC ainda não subiu */ }
        string[] log;
        lock (_log) log = [.. _log];
        return new
        {
            modo = _modo, tela_da_fila = _end.TelaDaFila, mainframe = mf, externos = ext, cdc, copia = _copia, policia = _policia.Serie(), policia_resumo = _policia.Resumo(),
            pico = _pico.Resumo(), consulta = _consulta, dia = _dia, lote = _loteResultado, log,
        };
    }

    public async Task<object> AcaoAsync(JsonElement acao)
    {
        var nome = acao.GetProperty("acao").GetString();
        switch (nome)
        {
            case "zerar":
                await _http.PostAsync(_end.Gestao + "/gestao/zerar", null);
                await _http.PostAsJsonAsync(_end.Externos + "/gestao/atrasos", new { ecv = 150, cadastro = 300 });
                _policia.Zerar();
                _pico.Zerar();
                _consulta = null;
                _dia = null;
                _loteResultado = null;
                _copia = null;
                _licenciadas = 0;
                lock (_log) _log.Clear();
                Log("tudo zerado: o banco voltou à massa inicial, as filas vazias, os atrasos normais");
                return new { ok = true };
            case "consultar": return await Consultar(acao.TryGetProperty("placa", out var p) ? p.GetString()! : Massa.PlacaDoExemplo);
            case "dia": return Dia(acao.GetProperty("lote_as").GetInt32());
            case "ecv_lenta":
                var lenta = acao.GetProperty("ligar").GetBoolean();
                await _http.PostAsJsonAsync(_end.Externos + "/gestao/atrasos", new { ecv = lenta ? 8000 : 150 });
                Log(lenta ? "a ECV ficou lenta: 8 s por vistoria" : "a ECV voltou ao normal: ~150 ms");
                return new { ok = true };
            case "timeout_requester":
                var ms = acao.GetProperty("ms").GetInt32();
                await _http.PostAsJsonAsync(_end.Gestao + "/gestao/config", new { timeout_do_requester_ms = ms });
                Log(ms > 0 ? $"o API requester agora desiste em {ms} ms" : "o API requester sem timeout: espera o que for");
                return new { ok = true };
            case "transferencias": return await Transferencias(acao.GetProperty("n").GetInt32());
            case "pico": return IniciarPico(acao.GetProperty("pela_fila").GetBoolean());
            case "cadastro_lento":
                var lento = acao.GetProperty("ligar").GetBoolean();
                await _http.PostAsJsonAsync(_end.Externos + "/gestao/atrasos", new { cadastro = lento ? 6000 : 300 });
                Log(lento ? "o cadastro nacional ficou lento: 6 s por resposta (a transferência espera 4 s)" : "o cadastro nacional voltou ao normal: ~300 ms");
                return new { ok = true };
            case "gravar_arquivo": return await GravarArquivo(acao.TryGetProperty("trailer_errado", out var te) && te.GetBoolean());
            case "submeter":
                return await Submeter(acao.GetProperty("commit").GetInt32(), acao.TryGetProperty("restart", out var r) && r.GetBoolean());
            case "falha_no_lote":
                var armar = acao.GetProperty("ligar").GetBoolean();
                await _http.PostAsJsonAsync(_end.Gestao + "/gestao/config", new { falha_no_lote = armar });
                Log(armar ? "a falha a 70% está armada (abend SB37: acabou o espaço do arquivo de saída)" : "a falha a 70% foi desarmada");
                return new { ok = true };
            case "licenciar_e_ler": return await LicenciarELer();
            default: return new { erro = $"ação {nome} não existe" };
        }
    }

    // ───────────────────────── 3.5 · o app fala com o mainframe: o copybook (a COMMAREA) ao lado do JSON do z/OS Connect
    private object? _consulta;

    /// <summary>
    /// A mesma consulta, pelos dois lados. O app chama a API (o JSON que o z/OS Connect devolve); o painel também mostra a COMMAREA
    /// da DEB1 como o programa a deixou, campo a campo, com o valor como o COBOL o vê (os zeros à esquerda, os espaços do fim,
    /// o sinal e a vírgula), e, na mesma linha, o que esse campo virou no JSON.
    /// </summary>
    private async Task<object> Consultar(string placa)
    {
        placa = Massa.Normalizar(placa);
        var cb = Copybook.Carregar("DEB1");
        var caminho = $"/placa/v1/veiculos/{placa}/debitos";
        var (stJ, corpoJ, msJ) = await Rest(HttpMethod.Get, $"{_end.ZosConnect}{caminho}");
        JsonNode? json = null;
        try { json = JsonNode.Parse(corpoJ); } catch { }

        // a COMMAREA, vista por dentro: o painel chama a mesma transação pelo gateway de transações e lê o registro com o copybook
        var pedido = cb.NovoRegistro();
        Ebcdic.Bytes(placa.PadRight(7)[..7]).CopyTo(pedido, 0);
        JsonObject? area = null;
        try
        {
            using var resp = await _http.PostAsync(_end.Gateway + "/cics/DEB1", new ByteArrayContent(pedido));
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            if (bytes.Length >= cb.Tamanho) area = cb.ParaJson(bytes);
        }
        catch (Exception e) { Log($"a COMMAREA da DEB1 não veio: {e.Message}"); }

        var linhas = new List<object>();
        void Linha(Campo c, JsonNode? valor, string noJson, int nivel, string tipo = "campo") => linhas.Add(new
        {
            campo = c.Nome, pic = c.Pic + (c.Tipo == TipoCampo.Compactado ? " COMP-3" : ""), cobol = Cobol(c, valor), json = noJson, nivel, tipo,
        });
        string Par(string chave, JsonNode? v) => v is null ? "—" : $"\"{chave}\": {v.ToJsonString(Json.Opcoes)}";

        var ok = stJ == 200 && json is JsonObject;
        if (area is not null)
        {
            Linha(cb.Achar("DEB1-PLACA"), area["pedido"]?["placa"], $"vem do caminho: …/veiculos/{placa}", 0, "pedido");
            var resposta = area["resposta"]!;
            var qtd = resposta["qtd_debitos"]?.GetValue<long>() ?? 0;
            foreach (var f in cb.Achar("DEB1-RESPOSTA").Filhos)
            {
                if (f.Nome == "DEB1-RETORNO")
                {
                    var r = RegrasDeResposta.Escolher(RegrasDeResposta.Deb1, resposta["retorno"]?.GetValue<long>() ?? -1);
                    Linha(f, resposta["retorno"], $"fora do corpo: decide o status pelas regras ({r.Status})", 0, "retorno");
                    continue;
                }
                if (f.Tipo != TipoCampo.Grupo)
                {
                    Linha(f, resposta[f.NomeJson], ok ? Par(f.NomeJson, json![f.NomeJson]) : $"não vai: o corpo é o erro ({stJ})", 0);
                    continue;
                }
                var itens = resposta[f.NomeJson] as JsonArray;
                for (var i = 0; i < f.OccursMax; i++)
                {
                    if (i >= qtd)
                    {
                        linhas.Add(new { campo = $"{f.Nome} ({i + 1})", pic = "", cobol = $"reservado, não vale: QTD-DEBITOS = {qtd:00}",
                                         json = "fora da lista", nivel = 0, tipo = "fora" });
                        continue;
                    }
                    linhas.Add(new { campo = $"{f.Nome} ({i + 1})", pic = "", cobol = "", json = $"debito[{i}]", nivel = 0, tipo = "grupo" });
                    foreach (var g in f.Filhos)
                        Linha(g, itens?[i]?[g.NomeJson], ok ? Par(g.NomeJson, json!["debito"]?[i]?[g.NomeJson]) : "—", 1);
                }
            }
        }
        var total = ok && json!["debito"] is JsonArray d ? d.Sum(x => x?["valor"]?.GetValue<decimal>() ?? 0) : (decimal?)null;
        var retorno = area?["resposta"]?["retorno"]?.GetValue<long>();
        var aplicada = retorno is { } rt ? RegrasDeResposta.Escolher(RegrasDeResposta.Deb1, rt) : null;
        var regras = RegrasDeResposta.Deb1.Select(r => new
        {
            condicao = r.Valor is { } v ? $"{r.Campo} = {v:00}" : $"qualquer outro {r.Campo}",
            status = r.Status,
            corpo = r.Erro is null ? "os campos da DEB1-RESPOSTA, mapeados" : $"{{\"erro\": \"{r.Erro}\"}}: texto fixo do mapeamento",
            aplicada = ReferenceEquals(r, aplicada),
        }).ToList();
        _consulta = new
        {
            placa, caminho, status_json = stJ, ms = Math.Round(msJ), linhas, regras, total = total is { } t ? Br.Reais(t) : null,
            json = json?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = Json.Opcoes.Encoder }),
        };
        return new { ok = true };
    }

    /// <summary>O valor como o programa COBOL o vê na COMMAREA: o texto com os espaços do fim, o número com os zeros à esquerda, o sinal e a vírgula.</summary>
    private static string Cobol(Campo c, JsonNode? v)
    {
        if (v is null) return "";
        var inv = CultureInfo.InvariantCulture;
        if (c.Tipo == TipoCampo.Texto) return "'" + v.GetValue<string>().PadRight(c.Digitos) + "'";
        var n = decimal.Parse(v.ToJsonString(), inv);
        var mascara = new string('0', c.Digitos - c.Escala) + (c.Escala > 0 ? "." + new string('0', c.Escala) : "");
        var txt = Math.Abs(n).ToString(mascara, inv).Replace('.', ',');
        return c.ComSinal ? (n < 0 ? "-" : "+") + txt : txt;
    }

    // ───────────────────────── 2.4 (opcional) · a cópia de leitura: o app licencia pelo mainframe e lê pela cópia, que vem atrás
    private object? _copia;
    private int _licenciadas;

    private async Task<int?> LicenciadoNaCopia(string placa)
    {
        var (st, corpo, _) = await Rest(HttpMethod.Get, $"{_end.Cdc}/app/v1/veiculos/{placa}");
        return st == 200 ? JsonNode.Parse(corpo)?["licenciado_ate"]?.GetValue<int>() : null;
    }

    private async Task<object> LicenciarELer()
    {
        var placa = Massa.Placa(4 + 9 * (_licenciadas++ % 222));      // uma placa com o licenciamento atrasado (licenciada até 2025)
        var passos = new List<object>();
        var t = Stopwatch.StartNew();
        void Passo(string onde, string oque, int? ano) =>
            passos.Add(new { s = Br.Num(t.Elapsed.TotalSeconds), onde, oque, ano });
        Passo("cópia", "o app lê antes de licenciar", await LicenciadoNaCopia(placa));
        var (st, corpo, _) = await Rest(HttpMethod.Post, _end.ZosConnect + "/placa/v1/licenciamentos", JsonContent.Create(new { placa, exercicio = 2026 }));
        if (st != 200) return new { erro = $"o licenciamento respondeu {st}: {corpo}" };
        var (_, sit, _) = await Rest(HttpMethod.Get, $"{_end.ZosConnect}/placa/v1/veiculos/{placa}/situacao");
        Passo("Db2", "o licenciamento confirmou (LIC1, pelo z/OS Connect)", JsonNode.Parse(sit)?["licenciado_ate"]?.GetValue<int>());
        Passo("cópia", "o app lê logo depois", await LicenciadoNaCopia(placa));
        _copia = new { placa, passos = passos.ToArray(), chegou_em = (string?)null, terminou = false };
        Log($"o app licenciou {placa} pelo mainframe e passa a ler pela cópia, a cada 0,25 s, até ela mostrar 2026");
        _ = Task.Run(async () =>
        {
            int? ano = null;
            while (t.Elapsed.TotalSeconds < 15)
            {
                await Task.Delay(250);
                ano = await LicenciadoNaCopia(placa);
                if (ano == 2026) break;
            }
            Passo("cópia", ano == 2026 ? "a cópia chegou: o app vê o licenciamento" : "a cópia não chegou em 15 s", ano);
            _copia = new { placa, passos = passos.ToArray(), chegou_em = ano == 2026 ? Br.Num(t.Elapsed.TotalSeconds) : null, terminou = true };
        });
        return new { ok = true, placa };
    }

    // ───────────────────────── 1.5 · o dia do mainframe: o consumo por hora e a média móvel de 4 horas (a R4HA)
    private object? _dia;

    /// <summary>O consumo online de cada hora (MSU), um dia típico do Placa: ilustrativo, não medido.</summary>
    public static readonly int[] Online = [70, 60, 55, 55, 60, 80, 130, 190, 250, 290, 310, 320, 300, 310, 320, 315, 300, 280, 250, 230, 200, 160, 120, 90];
    public const int Lote = 240;           // o lote das multas: +240 MSU por 4 horas

    public static (int[] Hora, double[] R4ha, double Pico, int HoraDoPico) CalcularDia(int loteAs)
    {
        var h = new int[24];
        for (var i = 0; i < 24; i++) h[i] = Online[i] + (((i - loteAs) % 24 + 24) % 24 < 4 ? Lote : 0);
        var r = new double[24];
        for (var i = 0; i < 24; i++) r[i] = (h[i] + h[(i + 23) % 24] + h[(i + 22) % 24] + h[(i + 21) % 24]) / 4.0;
        var pico = r.Max();
        return (h, r, pico, Array.IndexOf(r, pico));
    }

    private object Dia(int loteAs)
    {
        var (h, r, pico, hp) = CalcularDia(loteAs);
        var (_, _, picoNoite, _) = CalcularDia(1);
        _dia = new { lote_as = loteAs, hora = h, r4ha = r, pico, hora_do_pico = hp, pico_com_lote_a_noite = picoNoite };
        Log($"o dia com o lote às {loteAs}h: o pico da R4HA é {pico:F0} MSU, às {hp}h (com o lote à 1h: {picoNoite:F0})");
        return new { ok = true };
    }

    // ───────────────────────── 3.6 e 4.6 · as transferências (a vistoria pelo API requester; o cadastro nacional por mensagem)
    private async Task<object> Transferencias(int n)
    {
        Log($"{n} transferências ao mesmo tempo");
        var tarefas = Enumerable.Range(0, n).Select(async i =>
        {
            var placa = Massa.Placa(300 + Random.Shared.Next(1500));
            return await Rest(HttpMethod.Post, _end.ZosConnect + "/placa/v1/transferencias",
                JsonContent.Create(new { placa, cpf_comprador = 12345678909L }));
        });
        await Task.WhenAll(tarefas);
        return new { ok = true };
    }

    // ───────────────────────── 5.6 · o lote das multas, pelo z/OSMF
    private object? _loteResultado;
    public const string DataSetDoArquivo = "PLACA.MULTAS.D261202";

    public static string Jcl(int commit, bool restart) => string.Join('\n',
        $"//MULTAS   JOB (PLACA),'LOTE DAS MULTAS',CLASS=A,MSGCLASS=X{(restart ? ",RESTART=STEP020" : "")}",
        "//* O LOTE DAS MULTAS DAS 600 PREFEITURAS: VALIDA, APLICA E RESUME",
        "//STEP010  EXEC PGM=PLMVALID",
        $"//ENTRADA  DD DSN={DataSetDoArquivo},DISP=SHR",
        "//SYSPRINT DD SYSOUT=*",
        $"//STEP020  EXEC PGM=PLMAPLIC,PARM='COMMIT={commit}',COND=(4,LT)",
        $"//ENTRADA  DD DSN={DataSetDoArquivo},DISP=SHR",
        "//SAIDA    DD DSN=PLACA.MULTAS.APLIC.D261202,DISP=(NEW,CATLG,DELETE),",
        // no recomeço, o operador aumentou o espaço (o SB37 foi falta de espaço); o DELETE apagou a saída parcial no abend
        restart ? "//            SPACE=(TRK,(500,100))" : "//            SPACE=(TRK,(50,10))",
        "//SYSPRINT DD SYSOUT=*",
        "//STEP030  EXEC PGM=PLMRELAT,COND=(4,LT)",
        "//SYSPRINT DD SYSOUT=*");

    private async Task<object> GravarArquivo(bool trailerErrado)
    {
        var (st, _, _) = await Rest(HttpMethod.Get, $"{_end.Zosmf}/zosmf/restfiles/ds?dslevel=PLACA.MULTAS.*", zosmf: true);
        var (stC, _, _) = await Rest(HttpMethod.Post, $"{_end.Zosmf}/zosmf/restfiles/ds/{DataSetDoArquivo}",
            JsonContent.Create(new { volser = "PLC001", unit = "3390", dsorg = "PS", alcunit = "CYL", primary = 10, secondary = 5, recfm = "FB", blksize = 27920, lrecl = 80 }),
            zosmf: true);
        var linhas = Massa.ArquivoDasPrefeituras(trailerComQuantidade: trailerErrado ? Massa.MultasNoArquivo - 1 : null);
        var (stP, _, _) = await Rest(HttpMethod.Put, $"{_end.Zosmf}/zosmf/restfiles/ds/{DataSetDoArquivo}",
            new StringContent(string.Join('\n', linhas), Encoding.UTF8, "text/plain"), zosmf: true);
        Log($"o arquivo das prefeituras: {linhas.Count} registros de 80 posições (header, {linhas.Count - 2} multas, trailer)");
        return new { ok = st == 200 && stP == 204, criado = stC };
    }

    private async Task<object> Submeter(int commit, bool restart)
    {
        var jcl = Jcl(commit, restart);
        var (st, corpo, _) = await Rest(HttpMethod.Put, $"{_end.Zosmf}/zosmf/restjobs/jobs", new StringContent(jcl, Encoding.UTF8, "text/plain"), zosmf: true);
        if (st != 201) return new { erro = corpo };
        var doc = JsonNode.Parse(corpo)!;
        var nome = doc["jobname"]!.GetValue<string>();
        var id = doc["jobid"]!.GetValue<string>();
        _loteResultado = new { jcl, job = id, status = "INPUT", retcode = (string?)null, spool = Array.Empty<object>() };
        _ = Task.Run(() => Acompanhar(nome, id, jcl));
        return new { ok = true, job = id };
    }

    /// <summary>O orquestrador: consulta o status a cada segundo até o job terminar; depois lê o spool (o log e o SYSPRINT de cada passo).</summary>
    private async Task Acompanhar(string nome, string id, string jcl)
    {
        JsonNode? doc = null;
        for (var i = 0; i < 300; i++)
        {
            await Task.Delay(1000);
            var (st, corpo, _) = await Rest(HttpMethod.Get, $"{_end.Zosmf}/zosmf/restjobs/jobs/{nome}/{id}", zosmf: true);
            if (st != 200) continue;
            doc = JsonNode.Parse(corpo);
            var status = doc?["status"]?.GetValue<string>();
            _loteResultado = new { jcl, job = id, status, retcode = doc?["retcode"]?.GetValue<string?>(), spool = Array.Empty<object>() };
            if (status == "OUTPUT") break;
        }
        var (stF, arquivos, _) = await Rest(HttpMethod.Get, $"{_end.Zosmf}/zosmf/restjobs/jobs/{nome}/{id}/files", zosmf: true);
        var spool = new List<object>();
        if (stF == 200)
            foreach (var f in JsonNode.Parse(arquivos)!.AsArray())
            {
                var dd = f!["ddname"]!.GetValue<string>();
                if (dd == "JESJCL") continue;
                var (_, texto, _) = await Rest(HttpMethod.Get, f["records-url"]!.GetValue<string>(), zosmf: true);
                spool.Add(new { ddname = dd, stepname = f["stepname"]!.GetValue<string>(), texto });
            }
        _loteResultado = new { jcl, job = id, status = "OUTPUT", retcode = doc?["retcode"]?.GetValue<string?>(), spool };
        Log($"o job {nome}({id}) terminou: {doc?["retcode"]}");
    }
}
