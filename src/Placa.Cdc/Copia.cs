using System.Globalization;
using Dapper;
using Npgsql;
using NpgsqlTypes;
using Placa.Plataforma;

namespace Placa.Cdc;

/// <summary>O que o app lê da cópia: o veículo e os débitos dele, como estavam no "Db2" alguns segundos atrás.</summary>
public sealed record LidoDaCopia(Veiculo Veiculo, IReadOnlyList<Debito> Debitos);

/// <summary>
/// A cópia de leitura: um banco à parte, só com o que o app do cidadão lê (os veículos e os débitos). Ninguém grava nela além
/// do CDC; as gravações continuam no "Db2". No Docker, um segundo PostgreSQL; no plano B, em memória.
/// </summary>
public interface ICopia
{
    /// <summary>Apaga tudo e carrega a foto (a carga inicial do CDC).</summary>
    Task RecarregarAsync(IReadOnlyList<Mudanca> foto);

    /// <summary>Aplica as mudanças de uma transação do log, juntas.</summary>
    Task AplicarAsync(IReadOnlyList<Mudanca> mudancas);

    Task<LidoDaCopia?> LerAsync(string placa);
}

/// <summary>As tabelas da cópia: as colunas na ordem do "Db2", o tipo de cada uma e a chave.</summary>
internal static class Tabelas
{
    public static readonly Dictionary<string, (string Chave, (string Nome, string Tipo)[] Colunas)> Copiadas = new()
    {
        ["veiculos"] = ("placa", [("placa", "char(7)"), ("renavam", "char(11)"), ("proprietario", "text"), ("situacao", "text"),
            ("licenciado_ate", "int"), ("pontos", "int"), ("multas_abertas", "numeric(11,2)")]),
        ["debitos"] = ("id", [("id", "int"), ("placa", "char(7)"), ("tipo", "char(4)"), ("exercicio", "int"), ("valor", "numeric(9,2)"),
            ("vencimento", "int")]),
    };

    public static int Int(IReadOnlyDictionary<string, string?> c, string n) =>
        c.TryGetValue(n, out var v) && v is not null ? int.Parse(v, CultureInfo.InvariantCulture) : 0;

    public static decimal Dec(IReadOnlyDictionary<string, string?> c, string n) =>
        c.TryGetValue(n, out var v) && v is not null ? decimal.Parse(v, CultureInfo.InvariantCulture) : 0;

    public static string Txt(IReadOnlyDictionary<string, string?> c, string n) => c.TryGetValue(n, out var v) ? v ?? "" : "";

    public static Veiculo Veiculo(IReadOnlyDictionary<string, string?> c) => new()
    {
        Placa = Txt(c, "placa"), Renavam = Txt(c, "renavam"), Proprietario = Txt(c, "proprietario"), Situacao = Txt(c, "situacao"),
        LicenciadoAte = Int(c, "licenciado_ate"), Pontos = Int(c, "pontos"), MultasAbertas = Dec(c, "multas_abertas"),
    };

    public static Debito Debito(IReadOnlyDictionary<string, string?> c) =>
        new(Txt(c, "placa"), Txt(c, "tipo"), Int(c, "exercicio"), Dec(c, "valor"), Int(c, "vencimento"));
}

/// <summary>A cópia em memória (o plano B).</summary>
public sealed class CopiaEmMemoria : ICopia
{
    private readonly object _trava = new();
    private readonly Dictionary<string, IReadOnlyDictionary<string, string?>> _veiculos = [];
    private readonly SortedDictionary<int, IReadOnlyDictionary<string, string?>> _debitos = [];

    public Task RecarregarAsync(IReadOnlyList<Mudanca> foto)
    {
        lock (_trava)
        {
            _veiculos.Clear();
            _debitos.Clear();
            Aplicar(foto);
        }
        return Task.CompletedTask;
    }

    public Task AplicarAsync(IReadOnlyList<Mudanca> mudancas)
    {
        lock (_trava) Aplicar(mudancas);
        return Task.CompletedTask;
    }

    private void Aplicar(IReadOnlyList<Mudanca> mudancas)
    {
        foreach (var m in mudancas)
        {
            if (m.Tabela == "veiculos")
            {
                if (m.Op == 'T') _veiculos.Clear();
                else if (m.Op == 'D') _veiculos.Remove(Tabelas.Txt(m.Colunas, "placa"));
                else _veiculos[Tabelas.Txt(m.Colunas, "placa")] = m.Colunas;
            }
            else if (m.Tabela == "debitos")
            {
                if (m.Op == 'T') _debitos.Clear();
                else if (m.Op == 'D') _debitos.Remove(Tabelas.Int(m.Colunas, "id"));
                else _debitos[Tabelas.Int(m.Colunas, "id")] = m.Colunas;
            }
        }
    }

    public Task<LidoDaCopia?> LerAsync(string placa)
    {
        lock (_trava)
        {
            if (!_veiculos.TryGetValue(placa, out var v)) return Task.FromResult<LidoDaCopia?>(null);
            var debitos = _debitos.Values.Where(d => Tabelas.Txt(d, "placa") == placa).Select(Tabelas.Debito).ToList();
            return Task.FromResult<LidoDaCopia?>(new LidoDaCopia(Tabelas.Veiculo(v), debitos));
        }
    }
}

/// <summary>A cópia num PostgreSQL à parte (no Docker, o contêiner "copia"): as mesmas colunas, sem as tabelas que o app não lê.</summary>
public sealed class CopiaNoPostgres : ICopia
{
    private readonly NpgsqlDataSource _fonte;

    private CopiaNoPostgres(NpgsqlDataSource fonte) => _fonte = fonte;

    public static async Task<CopiaNoPostgres> ConectarAsync(string conexao)
    {
        var fonte = NpgsqlDataSource.Create(conexao);
        for (var tentativa = 1; ; tentativa++)
        {
            try
            {
                await using var c = await fonte.OpenConnectionAsync();
                await c.ExecuteAsync("""
                    CREATE TABLE IF NOT EXISTS veiculos (
                      placa char(7) PRIMARY KEY, renavam char(11), proprietario text, situacao text,
                      licenciado_ate int, pontos int, multas_abertas numeric(11,2));
                    CREATE TABLE IF NOT EXISTS debitos (
                      id int PRIMARY KEY, placa char(7), tipo char(4), exercicio int, valor numeric(9,2), vencimento int);
                    CREATE INDEX IF NOT EXISTS debitos_placa ON debitos (placa);
                    """);
                return new CopiaNoPostgres(fonte);
            }
            catch when (tentativa < 60) { await Task.Delay(1000); }
        }
    }

    public Task RecarregarAsync(IReadOnlyList<Mudanca> foto) =>
        AplicarAsync([Mudanca.Truncar("veiculos"), Mudanca.Truncar("debitos"), .. foto]);

    /// <summary>Uma transação na cópia, com um comando por mudança (num lote só, uma ida ao banco).</summary>
    public async Task AplicarAsync(IReadOnlyList<Mudanca> mudancas)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using var lote = new NpgsqlBatch(c, tx);
        foreach (var m in mudancas)
        {
            if (!Tabelas.Copiadas.TryGetValue(m.Tabela, out var t)) continue;
            NpgsqlBatchCommand cmd;
            if (m.Op == 'T') cmd = new NpgsqlBatchCommand($"TRUNCATE {m.Tabela}");
            else if (m.Op == 'D')
            {
                var tipo = t.Colunas.First(x => x.Nome == t.Chave).Tipo;
                cmd = new NpgsqlBatchCommand($"DELETE FROM {m.Tabela} WHERE {t.Chave} = $1::{tipo}");
                cmd.Parameters.Add(Texto(m.Colunas.GetValueOrDefault(t.Chave)));
            }
            else
            {
                var nomes = string.Join(", ", t.Colunas.Select(x => x.Nome));
                var valores = string.Join(", ", t.Colunas.Select((x, i) => $"${i + 1}::{x.Tipo}"));
                var sets = string.Join(", ", t.Colunas.Where(x => x.Nome != t.Chave).Select(x => $"{x.Nome} = EXCLUDED.{x.Nome}"));
                cmd = new NpgsqlBatchCommand(
                    $"INSERT INTO {m.Tabela} ({nomes}) VALUES ({valores}) ON CONFLICT ({t.Chave}) DO UPDATE SET {sets}");
                foreach (var (nome, _) in t.Colunas) cmd.Parameters.Add(Texto(m.Colunas.GetValueOrDefault(nome)));
            }
            lote.BatchCommands.Add(cmd);
        }
        if (lote.BatchCommands.Count > 0) await lote.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static NpgsqlParameter Texto(string? v) => new() { Value = (object?)v ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    public async Task<LidoDaCopia?> LerAsync(string placa)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        var v = await c.QuerySingleOrDefaultAsync<Veiculo>(
            """
            SELECT placa AS Placa, renavam AS Renavam, proprietario AS Proprietario, situacao AS Situacao, licenciado_ate AS LicenciadoAte,
                   pontos AS Pontos, multas_abertas AS MultasAbertas FROM veiculos WHERE placa = @placa
            """, new { placa });
        if (v is null) return null;
        var d = await c.QueryAsync<(string, string, int, decimal, int)>(
            "SELECT placa, tipo, exercicio, valor, vencimento FROM debitos WHERE placa = @placa ORDER BY id", new { placa });
        return new LidoDaCopia(v, d.Select(x => new Debito(x.Item1, x.Item2, x.Item3, x.Item4, x.Item5)).ToList());
    }
}
