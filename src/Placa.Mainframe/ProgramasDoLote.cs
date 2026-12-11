using System.Diagnostics;
using System.Globalization;
using Placa.Plataforma;

namespace Placa.Mainframe;

/// <summary>
/// Os programas do lote das multas, chamados pelos passos do JCL:
/// PLMVALID (STEP010) confere o arquivo: o header, o trailer (a contagem e a soma) e se o arquivo já foi processado;
/// PLMAPLIC (STEP020) aplica as multas no Db2, com o commit a cada N registros (PARM='COMMIT=N'; 0 = um commit só, no fim)
///   e o checkpoint gravado na mesma unidade de trabalho; no recomeço, continua depois do último checkpoint;
/// PLMRELAT (STEP030) escreve o resumo.
/// </summary>
public sealed class ProgramasDoLote(IDb2 db, Config config, Medidor medidor)
{
    public const string NomeDoCheckpoint = "MULTAS";
    public EstadoDoLote Estado { get; private set; } = new();

    // o ritmo: 100 registros a cada 80 ms (o arquivo inteiro, 30.000 registros, em ~24 s); na hora da madrugada, 4 h
    private const int Bloco = 100;
    private const int MsPorBloco = 80;
    private static readonly TimeSpan HoraPorRegistro = TimeSpan.FromHours(4) / Massa.MultasNoArquivo;

    public void Zerar() => Estado = new EstadoDoLote();

    public async Task<ResultadoDoPasso> RodarAsync(Passo p, Jes jes, Job job, List<string> sysprint)
    {
        try
        {
            return p.Programa switch
            {
                "PLMVALID" => await Validar(p, jes, sysprint),
                "PLMAPLIC" => await Aplicar(p, jes, sysprint),
                "PLMRELAT" => await Relatorio(jes, sysprint),
                _ => Falta(p, sysprint),
            };
        }
        catch (Exception e)
        {
            sysprint.Add($"PLM999E ERRO INESPERADO: {e.Message}");
            return new ResultadoDoPasso(0, "S0C4");
        }
    }

    private static ResultadoDoPasso Falta(Passo p, List<string> sysprint)
    {
        sysprint.Add($"CSV003I REQUESTED MODULE {p.Programa} NOT FOUND");
        return new ResultadoDoPasso(0, "S806");
    }

    private static List<string>? Entrada(Passo p, Jes jes, List<string> sysprint)
    {
        if (!p.Dds.TryGetValue("ENTRADA", out var dsn) || jes.DataSetDe(dsn) is not { } ds)
        {
            sysprint.Add($"PLM001E DATA SET DE ENTRADA NAO ENCONTRADO: {p.Dds.GetValueOrDefault("ENTRADA") ?? "(sem DD ENTRADA)"}");
            return null;
        }
        return ds.Registros;
    }

    private async Task<ResultadoDoPasso> Validar(Passo p, Jes jes, List<string> sysprint)
    {
        if (Entrada(p, jes, sysprint) is not { } regs) return new ResultadoDoPasso(12);
        await Task.Delay(800);
        jes.Relogio.Hora += TimeSpan.FromMinutes(5);
        var header = regs.FirstOrDefault();
        var trailer = regs.LastOrDefault();
        if (header is null || header[0] != '0' || trailer is null || trailer[0] != '9')
        {
            sysprint.Add("PLM010E ARQUIVO SEM HEADER OU SEM TRAILER");
            return new ResultadoDoPasso(8);
        }
        var seq = int.Parse(header.AsSpan(21, 6), CultureInfo.InvariantCulture);
        var detalhes = regs.Where(r => r.Length > 0 && r[0] == '1').ToList();
        var qtd = long.Parse(trailer.AsSpan(1, 9), CultureInfo.InvariantCulture);
        var soma = long.Parse(trailer.AsSpan(10, 13), CultureInfo.InvariantCulture);
        var somaLida = detalhes.Sum(d => long.Parse(d.AsSpan(40, 9), CultureInfo.InvariantCulture));
        sysprint.Add($"PLM011I ARQUIVO {seq:000000}: {detalhes.Count} DETALHES; TRAILER DIZ {qtd}");
        if (qtd != detalhes.Count || soma != somaLida)
        {
            sysprint.Add("PLM012E O TRAILER NAO BATE COM OS DETALHES: ARQUIVO INCOMPLETO OU CORROMPIDO");
            return new ResultadoDoPasso(8);
        }
        if (await db.ArquivoJaProcessadoAsync(seq))
        {
            sysprint.Add($"PLM013E O ARQUIVO {seq:000000} JA FOI PROCESSADO: NADA A FAZER");
            return new ResultadoDoPasso(8);
        }
        sysprint.Add("PLM014I ARQUIVO VALIDO");
        return new ResultadoDoPasso(0);
    }

    private async Task<ResultadoDoPasso> Aplicar(Passo p, Jes jes, List<string> sysprint)
    {
        if (Entrada(p, jes, sysprint) is not { } regs) return new ResultadoDoPasso(12);
        var intervalo = 0;
        if (p.Parm.StartsWith("COMMIT=", StringComparison.Ordinal)) intervalo = int.Parse(p.Parm.AsSpan(7), CultureInfo.InvariantCulture);
        var seq = int.Parse(regs[0].AsSpan(21, 6), CultureInfo.InvariantCulture);
        var multas = regs.Where(r => r.Length > 0 && r[0] == '1').Select(Massa.LerDetalhe).ToList();
        var ck = await db.CheckpointAsync(NomeDoCheckpoint);
        var est = new EstadoDoLote
        {
            Total = multas.Count, Modo = intervalo > 0 ? $"commit a cada {intervalo}" : "um commit só, no fim",
            RecomecouDepoisDe = ck, Processados = ck ?? 0, UltimoCommit = ck ?? 0, Rodando = true,
        };
        Estado = est;
        est.Cronometro.Start();
        sysprint.Add(intervalo > 0 ? $"PLM020I COMMIT A CADA {intervalo} REGISTROS, COM CHECKPOINT" : "PLM020I UM COMMIT SO, NO FIM (SEM CHECKPOINT)");
        sysprint.Add(ck is { } c ? $"PLM021I RECOMECANDO DEPOIS DO REGISTRO {c} (CHECKPOINT)" : "PLM021I COMECANDO DO REGISTRO 1");
        var pendentes = multas.Where(m => m.Seq > (ck ?? 0)).ToList();
        var falhaEm = (int)(multas.Count * 0.7);
        var presas = new HashSet<string>();
        var uow = await db.IniciarAsync();
        try
        {
            for (var i = 0; i < pendentes.Count; i += Bloco)
            {
                var t = Stopwatch.StartNew();
                var bloco = pendentes.GetRange(i, Math.Min(Bloco, pendentes.Count - i));
                await uow.AplicarMultasAsync(bloco);
                foreach (var m in bloco) presas.Add(m.Placa);
                est.Processados = bloco[^1].Seq;
                est.LinhasPresas = presas.Count;
                jes.Relogio.Hora += HoraPorRegistro * bloco.Count;
                medidor.Somar(MsPorBloco / 1000.0 * 0.9, lote: true);
                if (config.FalhaNoLote && est.Processados >= falhaEm)
                {
                    config.FalhaNoLote = false;                         // dispara uma vez: o operador aumenta o espaço e recomeça
                    await uow.RollbackAsync();
                    sysprint.Add($"PLM090E SEM ESPACO NO ARQUIVO DE SAIDA (DD SAIDA) NO REGISTRO {est.Processados}");
                    sysprint.Add(intervalo > 0
                        ? $"PLM091I DESFEITO O QUE NAO TINHA COMMIT; O CHECKPOINT ESTA NO REGISTRO {est.UltimoCommit}"
                        : "PLM091I DESFEITO TUDO: NAO HAVIA COMMIT NEM CHECKPOINT");
                    est.Processados = est.UltimoCommit;
                    est.LinhasPresas = 0;
                    est.Rodando = false;
                    return new ResultadoDoPasso(0, "SB37");
                }
                if (intervalo > 0 && est.Processados - est.UltimoCommit >= intervalo)
                {
                    await uow.GravarCheckpointAsync(NomeDoCheckpoint, est.Processados);
                    await uow.CommitAsync();
                    await uow.DisposeAsync();
                    uow = await db.IniciarAsync();
                    est.UltimoCommit = est.Processados;
                    est.Commits++;
                    presas.Clear();
                    est.LinhasPresas = 0;
                }
                var resto = MsPorBloco - (int)t.ElapsedMilliseconds;
                if (resto > 0) await Task.Delay(resto);
            }
            await uow.ApagarCheckpointAsync(NomeDoCheckpoint);
            await uow.MarcarArquivoAsync(seq);
            await uow.CommitAsync();
            est.Commits++;
            est.UltimoCommit = est.Processados;
            est.LinhasPresas = 0;
            sysprint.Add($"PLM029I {pendentes.Count} MULTAS APLICADAS NESTA EXECUCAO; {est.Commits} COMMITS");
            return new ResultadoDoPasso(0);
        }
        finally
        {
            est.Rodando = false;
            est.Cronometro.Stop();
            await uow.DisposeAsync();
        }
    }

    private async Task<ResultadoDoPasso> Relatorio(Jes jes, List<string> sysprint)
    {
        await Task.Delay(600);
        jes.Relogio.Hora += TimeSpan.FromMinutes(5);
        var c = await db.ContarAsync(NomeDoCheckpoint);
        sysprint.Add("PLACA - LOTE DAS MULTAS - RESUMO");
        sysprint.Add($"  MULTAS NO DB2 .......... {c.MultasAplicadas,10}");
        sysprint.Add($"  VALOR .................. {Br.Reais(c.Valor),14}");
        sysprint.Add($"  VEICULOS COM MULTA ..... {c.VeiculosComMulta,10}");
        sysprint.Add($"  TERMINOU AS ............ {jes.Relogio.Texto} ({(jes.Relogio.Hora <= jes.Relogio.Limite ? "DENTRO DA JANELA" : "DEPOIS DAS 6H: ESTOUROU A JANELA")})");
        return new ResultadoDoPasso(0);
    }
}
