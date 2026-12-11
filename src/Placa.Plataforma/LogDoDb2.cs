using System.Globalization;

namespace Placa.Plataforma;

/// <summary>
/// Uma mudança lida do log do "Db2", como o CDC a vê: a tabela, a operação (I insert, U update, D delete, T truncate) e as
/// colunas da linha, em texto. O CDC copia só o que o app lê: os veículos e os débitos.
/// </summary>
public sealed record Mudanca(string Tabela, char Op, IReadOnlyDictionary<string, string?> Colunas)
{
    public static readonly string[] TabelasCopiadas = ["veiculos", "debitos"];

    public static Mudanca DoVeiculo(char op, Veiculo v) => new("veiculos", op, new Dictionary<string, string?>
    {
        ["placa"] = v.Placa, ["renavam"] = v.Renavam, ["proprietario"] = v.Proprietario, ["situacao"] = v.Situacao,
        ["licenciado_ate"] = v.LicenciadoAte.ToString(CultureInfo.InvariantCulture), ["pontos"] = v.Pontos.ToString(CultureInfo.InvariantCulture),
        ["multas_abertas"] = v.MultasAbertas.ToString(CultureInfo.InvariantCulture),
    });

    public static Mudanca DoDebito(char op, int id, Debito d) => new("debitos", op, new Dictionary<string, string?>
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture), ["placa"] = d.Placa, ["tipo"] = d.Tipo,
        ["exercicio"] = d.Exercicio.ToString(CultureInfo.InvariantCulture), ["valor"] = d.Valor.ToString(CultureInfo.InvariantCulture),
        ["vencimento"] = d.Vencimento.ToString(CultureInfo.InvariantCulture),
    });

    public static Mudanca Truncar(string tabela) => new(tabela, 'T', new Dictionary<string, string?>());
}

/// <summary>Uma transação confirmada no log: o CDC aplica as mudanças dela juntas, na ordem, na cópia.</summary>
public sealed record TransacaoDoLog(long Id, DateTimeOffset Quando, IReadOnlyList<Mudanca> Mudancas);

/// <summary>O que o CDC precisa do banco de origem: a carga inicial (a foto das tabelas) e o log, a partir de onde parou.</summary>
public interface ILogDoDb2
{
    /// <summary>Prepara a leitura do log (no PostgreSQL, o slot de replicação lógica) e devolve a foto das tabelas copiadas.</summary>
    Task<IReadOnlyList<Mudanca>> PrepararAsync();

    /// <summary>As transações confirmadas desde a última leitura (só as que mexem nas tabelas copiadas).</summary>
    Task<IReadOnlyList<TransacaoDoLog>> LerAsync();
}
