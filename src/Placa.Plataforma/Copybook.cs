using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Placa.Plataforma;

public enum TipoCampo { Grupo, Texto, Numero, Compactado }

/// <summary>Um campo do copybook, com a posição dele no registro (o deslocamento a partir do byte 0).</summary>
public sealed class Campo
{
    public required string Nome { get; init; }
    public required int Nivel { get; init; }
    public TipoCampo Tipo { get; set; } = TipoCampo.Grupo;
    public int Digitos { get; set; }          // X(n): n caracteres; 9(n): n dígitos; S9(7)V99: 9 dígitos
    public int Escala { get; set; }           // os dígitos depois do V (a vírgula implícita)
    public bool ComSinal { get; set; }
    public int OccursMax { get; set; } = 1;   // OCCURS n TIMES (ou 0 TO n TIMES DEPENDING ON)
    public string? DependeDe { get; set; }
    public string Pic { get; set; } = "";
    public int Deslocamento { get; set; }
    public int TamanhoDoItem { get; set; }    // o tamanho de uma ocorrência
    public List<Campo> Filhos { get; } = [];

    public int Tamanho => TamanhoDoItem * OccursMax;

    /// <summary>O nome na API: sem o prefixo do programa, em minúsculas, com _ (DEB1-RENAVAM → renavam).</summary>
    public string NomeJson
    {
        get
        {
            var partes = Nome.Split('-');
            var semPrefixo = partes.Length > 1 ? string.Join('_', partes.Skip(1)) : Nome;
            return semPrefixo.ToLowerInvariant();
        }
    }
}

/// <summary>
/// O copybook: o leiaute do registro em COBOL. É o contrato de quem conversa com a transação: o z/OS Connect gera dele o
/// mapeamento para JSON (e o OpenAPI); quem lê à mão precisa repetir, byte a byte, o que ele diz. Aqui, um leitor pequeno:
/// níveis, PIC X(n), PIC 9(n), PIC S9(n)V99 COMP-3, OCCURS n TIMES e OCCURS 0 TO n TIMES DEPENDING ON.
/// </summary>
public sealed class Copybook
{
    public required string Nome { get; init; }
    public required string Fonte { get; init; }
    public required Campo Raiz { get; init; }
    public int Tamanho => Raiz.Tamanho;

    private static readonly Regex Linha = new(
        @"^\s*(?<nivel>\d{2})\s+(?<nome>[A-Z0-9-]+)(?<resto>.*?)\.\s*$", RegexOptions.Compiled);

    public static Copybook Carregar(string nome)
    {
        using var s = typeof(Copybook).Assembly.GetManifestResourceStream(nome + ".cpy")
                      ?? throw new InvalidOperationException($"copybook {nome} não encontrado");
        using var r = new StreamReader(s);
        return Ler(nome, r.ReadToEnd());
    }

    public static Copybook Ler(string nome, string fonte)
    {
        var pilha = new Stack<Campo>();
        Campo? raiz = null;
        foreach (var linha in Sentencas(fonte))
        {
            var m = Linha.Match(linha);
            if (!m.Success) throw new FormatException($"linha do copybook não entendida: {linha}");
            var campo = new Campo { Nome = m.Groups["nome"].Value, Nivel = int.Parse(m.Groups["nivel"].Value, CultureInfo.InvariantCulture) };
            Interpretar(campo, m.Groups["resto"].Value.Trim());
            while (pilha.Count > 0 && pilha.Peek().Nivel >= campo.Nivel) pilha.Pop();
            if (pilha.Count == 0)
            {
                if (raiz is not null) throw new FormatException("o copybook tem mais de um nível 01");
                raiz = campo;
            }
            else pilha.Peek().Filhos.Add(campo);
            pilha.Push(campo);
        }
        if (raiz is null) throw new FormatException("copybook vazio");
        Posicionar(raiz, 0);
        return new Copybook { Nome = nome, Fonte = fonte, Raiz = raiz };
    }

    /// <summary>As sentenças do copybook: o texto das colunas 8 a 72, juntando as linhas até o ponto final; * na coluna 7 é comentário.</summary>
    private static IEnumerable<string> Sentencas(string fonte)
    {
        var atual = "";
        foreach (var bruta in fonte.Split('\n'))
        {
            var linha = bruta.TrimEnd('\r');
            if (linha.Length > 6 && linha[6] == '*') continue;
            if (linha.Length <= 7 || string.IsNullOrWhiteSpace(linha[7..])) continue;
            var area = linha.Length > 72 ? linha[7..72] : linha[7..];
            atual = (atual + " " + area.Trim()).Trim();
            if (atual.EndsWith('.'))
            {
                yield return atual;
                atual = "";
            }
        }
        if (atual.Length > 0) throw new FormatException($"sentença sem ponto final: {atual}");
    }

    private static void Interpretar(Campo c, string resto)
    {
        var occ = Regex.Match(resto, @"OCCURS\s+(?:(\d+)\s+TO\s+)?(\d+)\s+TIMES(?:\s+DEPENDING\s+ON\s+([A-Z0-9-]+))?");
        if (occ.Success)
        {
            c.OccursMax = int.Parse(occ.Groups[2].Value, CultureInfo.InvariantCulture);
            if (occ.Groups[3].Success) c.DependeDe = occ.Groups[3].Value;
        }
        var pic = Regex.Match(resto, @"PIC\s+(\S+)");
        if (!pic.Success) return;                                        // grupo
        c.Pic = pic.Groups[1].Value;
        var p = c.Pic.ToUpperInvariant();
        static int Contar(string trecho)
        {
            var n = 0;
            foreach (Match m in Regex.Matches(trecho, @"[9X](?:\((\d+)\))?"))
                n += m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
            return n;
        }
        if (p.StartsWith('X'))
        {
            c.Tipo = TipoCampo.Texto;
            c.Digitos = Contar(p);
            return;
        }
        c.ComSinal = p.StartsWith('S');
        var corpo = p.TrimStart('S');
        var partes = corpo.Split('V');
        c.Escala = partes.Length > 1 ? Contar(partes[1]) : 0;
        c.Digitos = Contar(partes[0]) + c.Escala;
        c.Tipo = Regex.IsMatch(resto, @"\b(COMP-3|PACKED-DECIMAL)\b") ? TipoCampo.Compactado : TipoCampo.Numero;
    }

    private static int Posicionar(Campo c, int deslocamento)
    {
        c.Deslocamento = deslocamento;
        if (c.Tipo == TipoCampo.Grupo)
        {
            var d = deslocamento;
            foreach (var f in c.Filhos) d = Posicionar(f, d);
            c.TamanhoDoItem = d - deslocamento;
            // os filhos de um grupo com OCCURS ficam com o deslocamento relativo à 1ª ocorrência
        }
        else c.TamanhoDoItem = c.Tipo == TipoCampo.Compactado ? Comp3.Tamanho(c.Digitos) : c.Digitos;
        return deslocamento + c.Tamanho;
    }

    public Campo Achar(string nome) => Todos(Raiz).FirstOrDefault(c => c.Nome == nome)
                                       ?? throw new KeyNotFoundException($"{Nome}: campo {nome} não existe");

    public static IEnumerable<Campo> Todos(Campo c)
    {
        yield return c;
        foreach (var f in c.Filhos)
            foreach (var x in Todos(f)) yield return x;
    }

    // ───────────────────────── os bytes → JSON (o que o z/OS Connect faz na resposta)
    public JsonObject ParaJson(ReadOnlySpan<byte> registro, string? grupo = null)
    {
        var lidos = new Dictionary<string, JsonNode?>();
        var alvo = grupo is null ? Raiz : Achar(grupo);
        return (JsonObject)LerGrupo(alvo, registro, 0, lidos);
    }

    private JsonNode LerGrupo(Campo g, ReadOnlySpan<byte> reg, int base_, Dictionary<string, JsonNode?> lidos)
    {
        var o = new JsonObject();
        foreach (var f in g.Filhos)
        {
            if (f.OccursMax > 1 || f.DependeDe is not null)
            {
                var n = f.OccursMax;
                if (f.DependeDe is not null && lidos.TryGetValue(f.DependeDe, out var qtd) && qtd is not null)
                    n = Math.Min(n, int.Parse(qtd.ToJsonString(), CultureInfo.InvariantCulture));
                var arr = new JsonArray();
                for (var i = 0; i < n; i++)
                    arr.Add(LerItem(f, reg, base_ + i * f.TamanhoDoItem, lidos));
                o[f.NomeJson] = arr;
            }
            else o[f.NomeJson] = LerItem(f, reg, base_, lidos);
        }
        return o;
    }

    private JsonNode? LerItem(Campo f, ReadOnlySpan<byte> reg, int base_, Dictionary<string, JsonNode?> lidos)
    {
        if (f.Tipo == TipoCampo.Grupo) return LerGrupo(f, reg, base_, lidos);
        var fatia = reg.Slice(PosicaoAbsoluta(f, base_), f.TamanhoDoItem);
        JsonNode? v = f.Tipo switch
        {
            TipoCampo.Texto => JsonValue.Create(Ebcdic.Texto(fatia).TrimEnd()),
            TipoCampo.Numero => LerZonado(fatia, f),
            TipoCampo.Compactado => JsonValue.Create(Comp3.Descompactar(fatia, f.Escala)),
            _ => null,
        };
        lidos[f.Nome] = v?.DeepClone();
        return v;
    }

    /// <summary>
    /// O deslocamento do campo no registro, com as ocorrências: base_ é quanto o grupo com OCCURS já andou
    /// (ocorrência i × tamanho do item). Os deslocamentos calculados em Posicionar valem para a 1ª ocorrência.
    /// </summary>
    private static int PosicaoAbsoluta(Campo f, int base_) => f.Deslocamento + base_;

    private Campo? Pai(Campo f) => Todos(Raiz).FirstOrDefault(c => c.Filhos.Contains(f));

    private static JsonValue LerZonado(ReadOnlySpan<byte> fatia, Campo f)
    {
        var txt = Ebcdic.Texto(fatia);
        if (!txt.All(char.IsDigit)) throw new DadoInvalido($"{f.Nome}: '{txt}' não é número (S0C7)");
        var n = decimal.Parse(txt, CultureInfo.InvariantCulture);
        if (f.Escala > 0) return JsonValue.Create(n / (decimal)Math.Pow(10, f.Escala));
        return JsonValue.Create((long)n);
    }

    // ───────────────────────── JSON → bytes (o que o z/OS Connect faz no pedido; e o que o "programa COBOL" grava)
    public byte[] DeJson(JsonObject json, byte[]? registro = null, string? grupo = null)
    {
        registro ??= NovoRegistro();
        var alvo = grupo is null ? Raiz : Achar(grupo);
        GravarGrupo(alvo, json, registro, 0);
        return registro;
    }

    /// <summary>Um registro novo: espaços (X'40') nos textos, zeros nos números, como o programa inicializa.</summary>
    public byte[] NovoRegistro()
    {
        var r = new byte[Tamanho];
        Array.Fill(r, (byte)0x40);
        foreach (var f in Todos(Raiz).Where(c => c.Tipo != TipoCampo.Grupo))
        {
            var ocorrencias = Ocorrencias(f);
            foreach (var b in ocorrencias)
                Escrever(f, f.Tipo == TipoCampo.Texto ? JsonValue.Create("") : JsonValue.Create(0m), r, b);
        }
        return r;
    }

    private IEnumerable<int> Ocorrencias(Campo f)
    {
        // as bases de todas as ocorrências do campo (o produto das OCCURS dos grupos acima dele)
        IEnumerable<int> bases = [0];
        var caminho = new List<Campo>();
        for (var c = Pai(f); c is not null; c = Pai(c)) caminho.Add(c);
        foreach (var g in caminho.Where(c => c.OccursMax > 1))
            bases = bases.SelectMany(b => Enumerable.Range(0, g.OccursMax).Select(i => b + i * g.TamanhoDoItem));
        return bases;
    }

    private void GravarGrupo(Campo g, JsonObject json, byte[] reg, int base_)
    {
        foreach (var f in g.Filhos)
        {
            if (!json.TryGetPropertyValue(f.NomeJson, out var no) || no is null) continue;
            if (f.OccursMax > 1 || f.DependeDe is not null)
            {
                var arr = no.AsArray();
                for (var i = 0; i < Math.Min(arr.Count, f.OccursMax); i++)
                {
                    if (f.Tipo == TipoCampo.Grupo) GravarGrupo(f, arr[i]!.AsObject(), reg, base_ + i * f.TamanhoDoItem);
                    else Escrever(f, arr[i]!, reg, base_ + i * f.TamanhoDoItem);
                }
            }
            else if (f.Tipo == TipoCampo.Grupo) GravarGrupo(f, no.AsObject(), reg, base_);
            else Escrever(f, no, reg, base_);
        }
    }

    private static void Escrever(Campo f, JsonNode valor, byte[] reg, int base_)
    {
        var pos = f.Deslocamento + base_;
        switch (f.Tipo)
        {
            case TipoCampo.Texto:
                var s = (valor.GetValueKind() == System.Text.Json.JsonValueKind.String ? valor.GetValue<string>() : valor.ToJsonString())
                    .PadRight(f.Digitos)[..f.Digitos];
                Ebcdic.Bytes(s).CopyTo(reg, pos);
                break;
            case TipoCampo.Numero:
                var n = decimal.Truncate(Math.Abs(Num(valor)) * (decimal)Math.Pow(10, f.Escala));
                var z = n.ToString(CultureInfo.InvariantCulture).PadLeft(f.Digitos, '0');
                if (z.Length > f.Digitos) throw new DadoInvalido($"{f.Nome}: {n} não cabe em {f.Digitos} dígitos");
                Ebcdic.Bytes(z).CopyTo(reg, pos);
                break;
            case TipoCampo.Compactado:
                Comp3.Compactar(Num(valor), f.Digitos, f.Escala, f.ComSinal).CopyTo(reg, pos);
                break;
        }
    }

    private static decimal Num(JsonNode v) => v.GetValueKind() == System.Text.Json.JsonValueKind.String
        ? decimal.Parse(v.GetValue<string>(), CultureInfo.InvariantCulture)
        : decimal.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    // ───────────────────────── o OpenAPI (o z/OS Connect gera o contrato da API a partir do copybook)
    public JsonObject Esquema(string grupo)
    {
        var g = Achar(grupo);
        return EsquemaDe(g);
    }

    private static JsonObject EsquemaDe(Campo c)
    {
        JsonObject item;
        if (c.Tipo == TipoCampo.Grupo)
        {
            var props = new JsonObject();
            foreach (var f in c.Filhos) props[f.NomeJson] = EsquemaDe(f);
            item = new JsonObject { ["type"] = "object", ["properties"] = props };
        }
        else
        {
            item = c.Tipo switch
            {
                TipoCampo.Texto => new JsonObject { ["type"] = "string", ["maxLength"] = c.Digitos },
                _ when c.Escala > 0 => new JsonObject { ["type"] = "number", ["multipleOf"] = Math.Pow(10, -c.Escala) },
                _ => new JsonObject { ["type"] = "integer" },
            };
            item["description"] = $"{c.Nome} PIC {c.Pic}{(c.Tipo == TipoCampo.Compactado ? " COMP-3" : "")}";
        }
        if (c.OccursMax > 1 || c.DependeDe is not null)
            return new JsonObject { ["type"] = "array", ["maxItems"] = c.OccursMax, ["items"] = item };
        return item;
    }

    /// <summary>O mapa do registro: cada campo elementar, a posição, o tamanho e o tipo (para o dump do painel).</summary>
    public IEnumerable<object> Mapa() => Todos(Raiz).Where(c => c.Tipo != TipoCampo.Grupo).Select(c => new
    {
        campo = c.Nome, pic = c.Pic + (c.Tipo == TipoCampo.Compactado ? " COMP-3" : ""), inicio = c.Deslocamento,
        tamanho = c.TamanhoDoItem, ocorrencias = OcorrenciasDe(c), tipo = c.Tipo.ToString().ToLowerInvariant(),
    });

    private int OcorrenciasDe(Campo c)
    {
        var n = 1;
        for (var p = Pai(c); p is not null; p = Pai(p)) n *= p.OccursMax;
        return n;
    }
}
