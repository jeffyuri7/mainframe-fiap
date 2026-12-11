using System.Globalization;
using System.Text;

namespace Placa.Plataforma;

public sealed class Veiculo
{
    public required string Placa { get; init; }
    public required string Renavam { get; init; }
    public required string Proprietario { get; init; }
    public required string Situacao { get; init; }
    public int LicenciadoAte { get; set; }
    public int Pontos { get; set; }
    public decimal MultasAbertas { get; set; }
}

public sealed record Debito(string Placa, string Tipo, int Exercicio, decimal Valor, int Vencimento);

public sealed record Multa(int Seq, string Auto, int Prefeitura, string Placa, int Data, string Infracao, decimal Valor, int Pontos);

/// <summary>
/// A massa de dados do Placa, fictícia e sempre a mesma (o gerador tem semente fixa): 2.000 veículos, os débitos e o arquivo
/// das multas das 600 prefeituras. O PostgreSQL e o plano B em memória carregam a mesma massa.
/// </summary>
public static class Massa
{
    public const int Veiculos = 2000;
    public const int Prefeituras = 600;
    public const int MultasNoArquivo = 30000;
    public const string PlacaDoExemplo = "PLA1C21";        // a placa do ao vivo 3.5: tem um crédito (valor negativo)
    public const int SequenciaDoArquivo = 1203;             // o número do arquivo de hoje, no header

    private static readonly string[] Nomes = ["ANA", "BRUNO", "CARLA", "DIEGO", "ELISA", "FABIO", "GISELE", "HUGO", "IARA", "JOAO", "KARINA", "LUCAS", "MARTA", "NUNO", "OLGA", "PAULO"];
    private static readonly string[] Sobrenomes = ["ALVES", "BARROS", "COSTA", "DIAS", "ESTEVES", "FARIAS", "GOMES", "LIMA", "MOURA", "NUNES", "PRADO", "REIS", "SOUZA", "TAVARES"];

    /// <summary>PLA0A00 a PLA1J99: no formato do Mercosul (três letras, um número, uma letra, dois números). O último dígito é o final da placa.</summary>
    public static string Placa(int i) => $"PLA{i / 1000}{(char)('A' + i / 100 % 10)}{i % 100:00}";

    public static IEnumerable<Veiculo> TodosOsVeiculos()
    {
        for (var i = 0; i < Veiculos; i++)
        {
            yield return new Veiculo
            {
                Placa = Placa(i),
                Renavam = (40000000000L + i * 104729L).ToString(CultureInfo.InvariantCulture),
                Proprietario = $"{Nomes[i % Nomes.Length]} {Sobrenomes[i * 7 % Sobrenomes.Length]}",
                Situacao = i % 97 == 13 ? "ROUBO/FURTO" : i % 9 == 4 ? "LICENC. ATRASADO" : "REGULAR",
                LicenciadoAte = i % 9 == 4 ? 2025 : 2026,
            };
        }
    }

    public static IEnumerable<Debito> TodosOsDebitos()
    {
        for (var i = 0; i < Veiculos; i++)
        {
            var p = Placa(i);
            if (p == PlacaDoExemplo)
            {
                // a placa do ao vivo: o total certo é 1.600,95; quem ignora o sinal do crédito soma 1.775,55
                yield return new Debito(p, "IPVA", 2026, 1234.56m, 20260415);
                yield return new Debito(p, "LICE", 2026, 160.22m, 20261231);
                yield return new Debito(p, "MULT", 2026, 293.47m, 20260930);
                yield return new Debito(p, "CRED", 2025, -87.30m, 20260101);
                continue;
            }
            if (i % 3 != 0) yield return new Debito(p, "IPVA", 2026, 400 + i * 37 % 2600 + i % 100 / 100m, 20260415);
            if (i % 9 == 4) yield return new Debito(p, "LICE", 2026, 160.22m, 20261231);
            if (i % 11 == 5) yield return new Debito(p, "MULT", 2026, 195.23m, 20260930);
            if (i % 50 == 21) yield return new Debito(p, "CRED", 2025, -(10 + i % 90) - i % 100 / 100m, 20260101);
        }
    }

    private static readonly (string Codigo, decimal Valor, int Pontos)[] Infracoes =
        [("5452", 88.38m, 3), ("7455", 130.16m, 4), ("5185", 195.23m, 5), ("7463", 293.47m, 7)];

    /// <summary>As multas do arquivo de hoje (sempre as mesmas): cada uma num veículo da massa.</summary>
    public static IReadOnlyList<Multa> MultasDoArquivo()
    {
        var r = new Random(42);
        var lista = new List<Multa>(MultasNoArquivo);
        for (var s = 1; s <= MultasNoArquivo; s++)
        {
            var inf = Infracoes[r.Next(Infracoes.Length)];
            lista.Add(new Multa(s, $"A{SequenciaDoArquivo:0000}{s:00000}", 1 + (s - 1) * Prefeituras / MultasNoArquivo,
                Placa(r.Next(Veiculos)), 20261202, inf.Codigo, inf.Valor, inf.Pontos));
        }
        return lista;
    }

    // ───────────────────────── o arquivo das prefeituras: registros de 80 posições, com header e trailer
    //  0 · header:  0 PLACA-MULTAS  AAAAMMDD  seq(6)
    //  1 · detalhe: 1 seq(6) auto(10) prefeitura(4) placa(7) data(8) infração(4) valor(9, 2 decimais implícitos) pontos(1)
    //  9 · trailer: 9 quantidade de detalhes(9) soma dos valores(13, 2 decimais implícitos)
    public const int Lrecl = 80;

    public static List<string> ArquivoDasPrefeituras(int sequencia = SequenciaDoArquivo, int? trailerComQuantidade = null)
    {
        var multas = MultasDoArquivo();
        var linhas = new List<string>(multas.Count + 2)
        {
            Linha($"0PLACA-MULTAS20261202{sequencia:000000}"),
        };
        foreach (var m in multas)
            linhas.Add(Linha($"1{m.Seq:000000}{m.Auto}{m.Prefeitura:0000}{m.Placa}{m.Data:00000000}{m.Infracao}{(long)(m.Valor * 100):000000000}{m.Pontos}"));
        var soma = multas.Sum(m => m.Valor);
        linhas.Add(Linha($"9{trailerComQuantidade ?? multas.Count:000000000}{(long)(soma * 100):0000000000000}"));
        return linhas;
    }

    private static string Linha(string s) => s.PadRight(Lrecl);

    public static Multa LerDetalhe(string linha) => new(
        int.Parse(linha.AsSpan(1, 6), CultureInfo.InvariantCulture),
        linha.Substring(7, 10),
        int.Parse(linha.AsSpan(17, 4), CultureInfo.InvariantCulture),
        linha.Substring(21, 7),
        int.Parse(linha.AsSpan(28, 8), CultureInfo.InvariantCulture),
        linha.Substring(36, 4),
        long.Parse(linha.AsSpan(40, 9), CultureInfo.InvariantCulture) / 100m,
        linha[49] - '0');

    public static string Protocolo(string prefixo) => prefixo + DateTime.UtcNow.ToString("HHmmss", CultureInfo.InvariantCulture)
                                                      + Random.Shared.Next(10000).ToString("0000", CultureInfo.InvariantCulture);

    public static string Normalizar(string placa) => new StringBuilder(placa.Trim().ToUpperInvariant()).Replace("-", "").ToString();
}
