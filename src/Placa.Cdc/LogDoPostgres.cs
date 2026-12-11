using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Placa.Plataforma;

namespace Placa.Cdc;

/// <summary>
/// O log do "Db2" no PostgreSQL: a decodificação lógica do WAL (o log de transações do banco), com o plug-in test_decoding, que
/// vem com o PostgreSQL. É o que uma ferramenta de CDC faz no Db2 de verdade (ler o log, não as tabelas): o InfoSphere Data
/// Replication (IIDR) lê o log do Db2 for z/OS. O banco precisa de wal_level=logical (no docker-compose.yml).
/// </summary>
public sealed partial class LogDoPostgres(string conexao) : ILogDoDb2
{
    public const string Slot = "placa_cdc";
    private const int PorLeitura = 5000;        // o limite é conferido depois de cada commit: uma transação nunca vem pela metade

    private readonly NpgsqlDataSource _fonte = NpgsqlDataSource.Create(conexao);

    /// <summary>
    /// Cria o slot de replicação (do zero, a cada partida) e só então tira a foto das tabelas: o que for confirmado entre um e outro
    /// chega duas vezes (na foto e no log), e aplicar duas vezes dá no mesmo (a cópia grava a linha inteira pela chave).
    /// </summary>
    public async Task<IReadOnlyList<Mudanca>> PrepararAsync()
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await c.ExecuteAsync("SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = @Slot", new { Slot });
        await c.ExecuteAsync("SELECT pg_create_logical_replication_slot(@Slot, 'test_decoding')", new { Slot });
        var foto = new List<Mudanca>();
        foreach (var tabela in Mudanca.TabelasCopiadas)
        {
            await using var cmd = new NpgsqlCommand($"SELECT * FROM {tabela}", c);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var colunas = new Dictionary<string, string?>();
                for (var i = 0; i < r.FieldCount; i++)
                    colunas[r.GetName(i)] = r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!.TrimEnd();
                foto.Add(new Mudanca(tabela, 'I', colunas));
            }
        }
        return foto;
    }

    public async Task<IReadOnlyList<TransacaoDoLog>> LerAsync()
    {
        var todas = new List<TransacaoDoLog>();
        await using var c = await _fonte.OpenConnectionAsync();
        while (true)
        {
            var linhas = (await c.QueryAsync<string>(
                "SELECT data FROM pg_logical_slot_get_changes(@Slot, NULL, @PorLeitura)", new { Slot, PorLeitura })).ToList();
            if (linhas.Count == 0) break;
            todas.AddRange(Agrupar(linhas, DateTimeOffset.UtcNow));
            if (linhas.Count < PorLeitura) break;
        }
        return todas;
    }

    /// <summary>As linhas do test_decoding (BEGIN, uma linha por mudança, COMMIT) viram transações; só ficam as tabelas copiadas.</summary>
    public static IReadOnlyList<TransacaoDoLog> Agrupar(IEnumerable<string> linhas, DateTimeOffset quando)
    {
        var lista = new List<TransacaoDoLog>();
        List<Mudanca>? atual = null;
        long xid = 0;
        foreach (var linha in linhas)
        {
            if (linha.StartsWith("BEGIN", StringComparison.Ordinal))
            {
                atual = [];
                long.TryParse(linha.AsSpan(5).Trim(), out xid);
            }
            else if (linha.StartsWith("COMMIT", StringComparison.Ordinal))
            {
                if (atual is { Count: > 0 }) lista.Add(new TransacaoDoLog(xid, quando, atual));
                atual = null;
            }
            else if (atual is not null) atual.AddRange(Ler(linha));
        }
        return lista;
    }

    [GeneratedRegex(@"^table (?<tabelas>.+?): (?<op>INSERT|UPDATE|DELETE|TRUNCATE):(?<resto>.*)$")]
    private static partial Regex LinhaDaMudanca();

    [GeneratedRegex(@"(?<nome>\w+)\[(?<tipo>[^\]]+)\]:(?<valor>'(?:[^']|'')*'|null|\S+)")]
    private static partial Regex Coluna();

    /// <summary>
    /// Uma linha do test_decoding, por exemplo:
    /// <c>table public.veiculos: UPDATE: placa[character]:'PLA0A04' ... licenciado_ate[integer]:2026 ...</c>.
    /// O TRUNCATE traz a lista das tabelas; o UPDATE que muda a chave traz <c>old-key: ... new-tuple: ...</c> (vale a nova).
    /// </summary>
    public static IEnumerable<Mudanca> Ler(string linha)
    {
        var m = LinhaDaMudanca().Match(linha);
        if (!m.Success) yield break;
        var tabelas = m.Groups["tabelas"].Value.Split(", ").Select(t => t[(t.LastIndexOf('.') + 1)..].Trim('"'));
        var op = m.Groups["op"].Value;
        if (op == "TRUNCATE")
        {
            foreach (var t in tabelas.Where(t => Mudanca.TabelasCopiadas.Contains(t))) yield return Mudanca.Truncar(t);
            yield break;
        }
        var tabela = tabelas.First();
        if (!Mudanca.TabelasCopiadas.Contains(tabela)) yield break;
        var resto = m.Groups["resto"].Value;
        var novo = resto.IndexOf("new-tuple:", StringComparison.Ordinal);
        if (novo >= 0) resto = resto[(novo + "new-tuple:".Length)..];
        var colunas = new Dictionary<string, string?>();
        foreach (Match c in Coluna().Matches(resto))
        {
            var v = c.Groups["valor"].Value;
            colunas[c.Groups["nome"].Value] = v == "null" ? null
                : v.StartsWith('\'') ? v[1..^1].Replace("''", "'", StringComparison.Ordinal).TrimEnd() : v;
        }
        yield return new Mudanca(tabela, op[0], colunas);
    }
}
