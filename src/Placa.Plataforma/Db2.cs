namespace Placa.Plataforma;

/// <summary>A leitura esperou o lock além do prazo (no Db2, o SQLCODE −911: timeout, e a unidade de trabalho volta).</summary>
public sealed class TimeoutDeLock(string placa) : Exception($"SQLCODE -911: timeout esperando o lock de {placa}");

public sealed record SituacaoPolicia(string Placa, string Situacao, int LicenciadoAte, int Pontos, decimal MultasAbertas);

public sealed record Transferencia(long Id, string Placa, string Situacao, string? Laudo, string? CorrelId, DateTimeOffset Quando);

public sealed record ContagemDoLote(int MultasAplicadas, decimal Valor, int? Checkpoint, int VeiculosComMulta);

/// <summary>
/// O "Db2" do Placa: no Docker, um PostgreSQL; no plano B, em memória. O que importa para a aula é o lock: a consulta da polícia
/// lê como o Db2 lê com cursor stability (espera o lock de quem alterou a linha e ainda não confirmou). O PostgreSQL não espera
/// numa leitura comum (ele lê a versão confirmada); por isso a consulta da polícia usa SELECT ... FOR SHARE, que espera.
/// </summary>
public interface IDb2
{
    Task ZerarAsync();
    Task<Veiculo?> VeiculoAsync(string placa);
    Task<IReadOnlyList<Debito>> DebitosAsync(string placa);
    Task<SituacaoPolicia?> ConsultaDaPoliciaAsync(string placa, TimeSpan esperaMaximaPorLock);
    Task LicenciarAsync(string placa, int exercicio, string protocolo);
    Task NovaTransferenciaAsync(string placa, string situacao, string? laudo, string? correlId);
    /// <summary>Muda a situação da transferência que esperava esta resposta; devolve a situação anterior (null se não achou).</summary>
    Task<string?> ResponderTransferenciaAsync(string correlId, string situacao);
    Task<int> ExpirarTransferenciasAsync(DateTimeOffset aguardandoDesde, string situacao);
    Task<IReadOnlyList<Transferencia>> TransferenciasAsync(int ultimas);
    Task<IUnidadeDeTrabalho> IniciarAsync();
    Task<int?> CheckpointAsync(string job);
    Task<bool> ArquivoJaProcessadoAsync(int sequencia);
    Task<ContagemDoLote> ContarAsync(string job);
}

/// <summary>A unidade de trabalho do lote: tudo o que ela gravou vale junto no commit, ou volta junto no rollback (e os locks seguem até lá).</summary>
public interface IUnidadeDeTrabalho : IAsyncDisposable
{
    Task AplicarMultasAsync(IReadOnlyList<Multa> multas);
    Task GravarCheckpointAsync(string job, int ultimoRegistro);
    Task ApagarCheckpointAsync(string job);
    Task MarcarArquivoAsync(int sequencia);
    Task CommitAsync();
    Task RollbackAsync();
}
