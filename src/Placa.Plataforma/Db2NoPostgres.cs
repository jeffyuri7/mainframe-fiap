using Dapper;
using Npgsql;
using NpgsqlTypes;

namespace Placa.Plataforma;

/// <summary>O "Db2" no PostgreSQL (no Docker). As tabelas são criadas e carregadas aqui, com a mesma massa do plano B.</summary>
public sealed class Db2NoPostgres : IDb2
{
    private readonly NpgsqlDataSource _fonte;

    public const string Esquema = """
        CREATE TABLE IF NOT EXISTS veiculos (
          placa char(7) PRIMARY KEY, renavam char(11) NOT NULL, proprietario text NOT NULL, situacao text NOT NULL,
          licenciado_ate int NOT NULL, pontos int NOT NULL DEFAULT 0, multas_abertas numeric(11,2) NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS debitos (
          id serial PRIMARY KEY, placa char(7) NOT NULL, tipo char(4) NOT NULL, exercicio int NOT NULL, valor numeric(9,2) NOT NULL, vencimento int NOT NULL);
        CREATE INDEX IF NOT EXISTS debitos_placa ON debitos (placa);
        CREATE TABLE IF NOT EXISTS multas (
          auto char(10) PRIMARY KEY, placa char(7) NOT NULL, prefeitura int NOT NULL, infracao char(4) NOT NULL, valor numeric(9,2) NOT NULL, pontos int NOT NULL);
        CREATE TABLE IF NOT EXISTS licenciamentos (id bigserial PRIMARY KEY, placa char(7) NOT NULL, exercicio int NOT NULL, protocolo text NOT NULL, quando timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS transferencias (
          id bigserial PRIMARY KEY, placa char(7) NOT NULL, situacao text NOT NULL, laudo text, correl_id text, quando timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS transferencias_correl ON transferencias (correl_id);
        CREATE TABLE IF NOT EXISTS checkpoint (job text PRIMARY KEY, ultimo_registro int NOT NULL, quando timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS arquivos_processados (sequencia int PRIMARY KEY, quando timestamptz NOT NULL DEFAULT now());
        """;

    private Db2NoPostgres(NpgsqlDataSource fonte) => _fonte = fonte;

    public static async Task<Db2NoPostgres> ConectarAsync(string conexao)
    {
        var fonte = NpgsqlDataSource.Create(conexao);
        for (var tentativa = 1; ; tentativa++)
        {
            try
            {
                await using var c = await fonte.OpenConnectionAsync();
                await c.ExecuteAsync(Esquema);
                break;
            }
            catch when (tentativa < 60) { await Task.Delay(1000); }
        }
        var db = new Db2NoPostgres(fonte);
        await using (var c = await fonte.OpenConnectionAsync())
            if (await c.ExecuteScalarAsync<long>("SELECT count(*) FROM veiculos") == 0) await db.ZerarAsync();
        return db;
    }

    public async Task ZerarAsync()
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await c.ExecuteAsync("TRUNCATE veiculos, debitos, multas, licenciamentos, transferencias, checkpoint, arquivos_processados RESTART IDENTITY");
        await using (var imp = await c.BeginBinaryImportAsync(
                         "COPY veiculos (placa, renavam, proprietario, situacao, licenciado_ate) FROM STDIN (FORMAT BINARY)"))
        {
            foreach (var v in Massa.TodosOsVeiculos())
            {
                await imp.StartRowAsync();
                await imp.WriteAsync(v.Placa, NpgsqlDbType.Char);
                await imp.WriteAsync(v.Renavam, NpgsqlDbType.Char);
                await imp.WriteAsync(v.Proprietario, NpgsqlDbType.Text);
                await imp.WriteAsync(v.Situacao, NpgsqlDbType.Text);
                await imp.WriteAsync(v.LicenciadoAte, NpgsqlDbType.Integer);
            }
            await imp.CompleteAsync();
        }
        await using (var imp = await c.BeginBinaryImportAsync(
                         "COPY debitos (placa, tipo, exercicio, valor, vencimento) FROM STDIN (FORMAT BINARY)"))
        {
            foreach (var d in Massa.TodosOsDebitos())
            {
                await imp.StartRowAsync();
                await imp.WriteAsync(d.Placa, NpgsqlDbType.Char);
                await imp.WriteAsync(d.Tipo, NpgsqlDbType.Char);
                await imp.WriteAsync(d.Exercicio, NpgsqlDbType.Integer);
                await imp.WriteAsync(d.Valor, NpgsqlDbType.Numeric);
                await imp.WriteAsync(d.Vencimento, NpgsqlDbType.Integer);
            }
            await imp.CompleteAsync();
        }
    }

    public async Task<Veiculo?> VeiculoAsync(string placa)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        return await c.QuerySingleOrDefaultAsync<Veiculo>(
            """
            SELECT placa AS Placa, renavam AS Renavam, proprietario AS Proprietario, situacao AS Situacao, licenciado_ate AS LicenciadoAte,
                   pontos AS Pontos, multas_abertas AS MultasAbertas FROM veiculos WHERE placa = @placa
            """, new { placa });
    }

    public async Task<IReadOnlyList<Debito>> DebitosAsync(string placa)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        var r = await c.QueryAsync<(string, string, int, decimal, int)>(
            "SELECT placa, tipo, exercicio, valor, vencimento FROM debitos WHERE placa = @placa ORDER BY id", new { placa });
        return r.Select(x => new Debito(x.Item1, x.Item2, x.Item3, x.Item4, x.Item5)).ToList();
    }

    public async Task<SituacaoPolicia?> ConsultaDaPoliciaAsync(string placa, TimeSpan esperaMaximaPorLock)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        try
        {
            await c.ExecuteAsync($"SET LOCAL lock_timeout = '{(int)esperaMaximaPorLock.TotalMilliseconds}ms'", transaction: tx);
            var v = await c.QuerySingleOrDefaultAsync<(string, string, int, int, decimal)?>(
                "SELECT placa, situacao, licenciado_ate, pontos, multas_abertas FROM veiculos WHERE placa = @placa FOR SHARE",
                new { placa }, tx);
            await tx.CommitAsync();
            return v is { } x ? new SituacaoPolicia(x.Item1, x.Item2, x.Item3, x.Item4, x.Item5) : null;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new TimeoutDeLock(placa);
        }
    }

    public async Task LicenciarAsync(string placa, int exercicio, string protocolo)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("INSERT INTO licenciamentos (placa, exercicio, protocolo) VALUES (@placa, @exercicio, @protocolo)",
            new { placa, exercicio, protocolo }, tx);
        await c.ExecuteAsync("UPDATE veiculos SET licenciado_ate = GREATEST(licenciado_ate, @exercicio) WHERE placa = @placa",
            new { placa, exercicio }, tx);
        await tx.CommitAsync();
    }

    public async Task NovaTransferenciaAsync(string placa, string situacao, string? laudo, string? correlId)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await c.ExecuteAsync("INSERT INTO transferencias (placa, situacao, laudo, correl_id) VALUES (@placa, @situacao, @laudo, @correlId)",
            new { placa, situacao, laudo, correlId });
    }

    public async Task<string?> ResponderTransferenciaAsync(string correlId, string situacao)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var antes = await c.QuerySingleOrDefaultAsync<string?>(
            "SELECT situacao FROM transferencias WHERE correl_id = @correlId FOR UPDATE", new { correlId }, tx);
        if (antes is not null && antes.StartsWith("AGUARDANDO", StringComparison.Ordinal))
            await c.ExecuteAsync("UPDATE transferencias SET situacao = @situacao WHERE correl_id = @correlId", new { correlId, situacao }, tx);
        await tx.CommitAsync();
        return antes;
    }

    public async Task<int> ExpirarTransferenciasAsync(DateTimeOffset aguardandoDesde, string situacao)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        return await c.ExecuteAsync(
            "UPDATE transferencias SET situacao = @situacao WHERE situacao LIKE 'AGUARDANDO%' AND quando < @aguardandoDesde",
            new { situacao, aguardandoDesde });
    }

    public async Task<IReadOnlyList<Transferencia>> TransferenciasAsync(int ultimas)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        var r = await c.QueryAsync<(long, string, string, string?, string?, DateTime)>(
            "SELECT id, placa, situacao, laudo, correl_id, quando FROM transferencias ORDER BY id DESC LIMIT @ultimas", new { ultimas });
        return r.Select(x => new Transferencia(x.Item1, x.Item2, x.Item3, x.Item4, x.Item5, new DateTimeOffset(x.Item6, TimeSpan.Zero))).ToList();
    }

    public async Task<IUnidadeDeTrabalho> IniciarAsync()
    {
        var c = await _fonte.OpenConnectionAsync();
        var tx = await c.BeginTransactionAsync();
        return new Unidade(c, tx);
    }

    public async Task<int?> CheckpointAsync(string job)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        return await c.QuerySingleOrDefaultAsync<int?>("SELECT ultimo_registro FROM checkpoint WHERE job = @job", new { job });
    }

    public async Task<bool> ArquivoJaProcessadoAsync(int sequencia)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        return await c.ExecuteScalarAsync<long>("SELECT count(*) FROM arquivos_processados WHERE sequencia = @sequencia", new { sequencia }) > 0;
    }

    public async Task<ContagemDoLote> ContarAsync(string job)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        var (n, v) = await c.QuerySingleAsync<(long, decimal)>("SELECT count(*), coalesce(sum(valor), 0) FROM multas");
        var comMulta = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM veiculos WHERE pontos > 0");
        var ck = await c.QuerySingleOrDefaultAsync<int?>("SELECT ultimo_registro FROM checkpoint WHERE job = @job", new { job });
        return new ContagemDoLote((int)n, v, ck, (int)comMulta);
    }

    private sealed class Unidade(NpgsqlConnection c, NpgsqlTransaction tx) : IUnidadeDeTrabalho
    {
        private bool _fim;

        public async Task AplicarMultasAsync(IReadOnlyList<Multa> multas)
        {
            await using var lote = new NpgsqlBatch(c, tx);
            foreach (var m in multas)
            {
                var ins = new NpgsqlBatchCommand(
                    "INSERT INTO multas (auto, placa, prefeitura, infracao, valor, pontos) VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (auto) DO NOTHING");
                ins.Parameters.Add(new NpgsqlParameter { Value = m.Auto });
                ins.Parameters.Add(new NpgsqlParameter { Value = m.Placa });
                ins.Parameters.Add(new NpgsqlParameter { Value = m.Prefeitura });
                ins.Parameters.Add(new NpgsqlParameter { Value = m.Infracao });
                ins.Parameters.Add(new NpgsqlParameter { Value = m.Valor });
                ins.Parameters.Add(new NpgsqlParameter { Value = m.Pontos });
                lote.BatchCommands.Add(ins);
                var upd = new NpgsqlBatchCommand("UPDATE veiculos SET pontos = pontos + $1, multas_abertas = multas_abertas + $2 WHERE placa = $3");
                upd.Parameters.Add(new NpgsqlParameter { Value = m.Pontos });
                upd.Parameters.Add(new NpgsqlParameter { Value = m.Valor });
                upd.Parameters.Add(new NpgsqlParameter { Value = m.Placa });
                lote.BatchCommands.Add(upd);
            }
            await lote.ExecuteNonQueryAsync();
        }

        public Task GravarCheckpointAsync(string job, int ultimoRegistro) => c.ExecuteAsync(
            "INSERT INTO checkpoint (job, ultimo_registro) VALUES (@job, @ultimoRegistro) ON CONFLICT (job) DO UPDATE SET ultimo_registro = @ultimoRegistro, quando = now()",
            new { job, ultimoRegistro }, tx);

        public Task ApagarCheckpointAsync(string job) => c.ExecuteAsync("DELETE FROM checkpoint WHERE job = @job", new { job }, tx);

        public Task MarcarArquivoAsync(int sequencia) => c.ExecuteAsync(
            "INSERT INTO arquivos_processados (sequencia) VALUES (@sequencia) ON CONFLICT DO NOTHING", new { sequencia }, tx);

        public async Task CommitAsync()
        {
            await tx.CommitAsync();
            _fim = true;
        }

        public async Task RollbackAsync()
        {
            if (!_fim) await tx.RollbackAsync();
            _fim = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_fim) { try { await tx.RollbackAsync(); } catch { /* a conexão já caiu */ } }
            await tx.DisposeAsync();
            await c.DisposeAsync();
        }
    }
}
