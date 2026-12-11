using Placa.Mainframe;
using Placa.Plataforma;

namespace Placa.Tests;

/// <summary>O CICS (o limite de tarefas), a fila (a expiração e o CorrelId) e o lote (o arquivo e o recomeço do checkpoint).</summary>
public class MainframeTestes
{
    [Fact]
    public async Task Cics_nunca_roda_mais_que_4_tarefas_ao_mesmo_tempo()
    {
        var cics = new Cics(new Medidor());
        var agora = 0;
        var maximo = 0;
        var chamadas = Enumerable.Range(0, 20).Select(_ => cics.ExecutarAsync("DEB1", async ctx =>
        {
            var n = Interlocked.Increment(ref agora);
            lock (cics) maximo = Math.Max(maximo, n);
            await ctx.Cpu(30);
            Interlocked.Decrement(ref agora);
            return true;
        }));
        await Task.WhenAll(chamadas);
        Assert.Equal(Cics.Tarefas, maximo);
    }

    [Fact]
    public async Task Fila_descarta_a_mensagem_vencida_e_conta_como_expirada()
    {
        var fila = new FilaEmMemoria();
        await fila.PutAsync(Filas.PedidoCadNac, Mensagem.Nova("vence", expira: TimeSpan.FromMilliseconds(50)));
        await fila.PutAsync(Filas.PedidoCadNac, Mensagem.Nova("chega"));
        await Task.Delay(120);
        var lidas = new List<string>();
        using var parar = new CancellationTokenSource();
        _ = fila.ConsumirAsync(Filas.PedidoCadNac, 1, m => { lock (lidas) lidas.Add(m.Corpo); return Task.CompletedTask; }, parar.Token);
        await Task.Delay(300);
        parar.Cancel();
        Assert.Equal(["chega"], lidas);
        Assert.Equal(1, await fila.ExpiradasAsync());
    }

    [Fact]
    public async Task Request_reply_a_resposta_leva_o_MsgId_do_pedido_no_CorrelId()
    {
        var fila = new FilaEmMemoria();
        var pedido = Mensagem.Nova("TRF1 PLA1C21", replyTo: Filas.RespostaCadNac, expira: TimeSpan.FromSeconds(4));
        await fila.PutAsync(Filas.PedidoCadNac, pedido);
        using var parar = new CancellationTokenSource();
        // o "cadastro nacional": lê o pedido e responde na fila que o pedido indicou, com o CorrelId = MsgId do pedido
        _ = fila.ConsumirAsync(Filas.PedidoCadNac, 1, m => fila.PutAsync(m.ReplyTo!, Mensagem.Nova("OK", correlId: m.MsgId)), parar.Token);
        var resposta = new TaskCompletionSource<Mensagem>();
        _ = fila.ConsumirAsync(Filas.RespostaCadNac, 1, m => { resposta.TrySetResult(m); return Task.CompletedTask; }, parar.Token);
        var r = await resposta.Task.WaitAsync(TimeSpan.FromSeconds(3));
        parar.Cancel();
        Assert.Equal(pedido.MsgId, r.CorrelId);
    }

    [Fact]
    public async Task Unidade_de_trabalho_o_rollback_desfaz_as_multas_e_o_checkpoint_mas_nao_o_que_teve_commit()
    {
        var db = new Db2EmMemoria();
        var multas = Massa.MultasDoArquivo();
        var uow = await db.IniciarAsync();
        await uow.AplicarMultasAsync(multas.Take(100).ToList());
        await uow.GravarCheckpointAsync("MULTAS", 100);
        await uow.CommitAsync();
        await uow.DisposeAsync();

        var outra = await db.IniciarAsync();
        await outra.AplicarMultasAsync(multas.Skip(100).Take(100).ToList());
        await outra.GravarCheckpointAsync("MULTAS", 200);
        await outra.RollbackAsync();

        var c = await db.ContarAsync("MULTAS");
        Assert.Equal(100, c.MultasAplicadas);
        Assert.Equal(100, c.Checkpoint);
    }

    [Fact]
    public async Task Arquivo_o_trailer_confere_a_quantidade_e_a_soma()
    {
        var linhas = Massa.ArquivoDasPrefeituras();
        Assert.All(linhas, l => Assert.Equal(Massa.Lrecl, l.Length));
        Assert.Equal('0', linhas[0][0]);
        Assert.Equal('9', linhas[^1][0]);
        Assert.Equal(Massa.MultasNoArquivo, linhas.Count - 2);
        var errado = Massa.ArquivoDasPrefeituras(trailerComQuantidade: Massa.MultasNoArquivo - 1);
        Assert.NotEqual(linhas[^1], errado[^1]);
        await Task.CompletedTask;
    }

    /// <summary>O ao vivo 5.6 inteiro, sem o painel: cai a 70%, recomeça do checkpoint e termina dentro da janela (~35 s).</summary>
    [Fact]
    public async Task Lote_com_commit_a_cada_500_recomeca_do_checkpoint_e_termina_dentro_da_janela()
    {
        var db = new Db2EmMemoria();
        var config = new Config();
        var programas = new ProgramasDoLote(db, config, new Medidor());
        var jes = new Jes(programas);
        jes.Criar(new DataSet { Nome = "PLACA.MULTAS.D261202", Registros = Massa.ArquivoDasPrefeituras() });

        var primeiro = jes.Submeter(Jcl(restart: false), "PLACA");
        await Esperar(primeiro);
        Assert.Equal("ABEND SB37", primeiro.Retcode);
        var ck = (await db.ContarAsync(ProgramasDoLote.NomeDoCheckpoint)).Checkpoint;
        Assert.NotNull(ck);
        Assert.Equal(0, ck!.Value % 500);
        Assert.Equal(ck.Value, (await db.ContarAsync(ProgramasDoLote.NomeDoCheckpoint)).MultasAplicadas);

        var recomeco = jes.Submeter(Jcl(restart: true), "PLACA");
        await Esperar(recomeco);
        Assert.Equal("CC 0000", recomeco.Retcode);
        var final = await db.ContarAsync(ProgramasDoLote.NomeDoCheckpoint);
        Assert.Equal(Massa.MultasNoArquivo, final.MultasAplicadas);
        Assert.Null(final.Checkpoint);
        Assert.True(jes.Relogio.Hora <= jes.Relogio.Limite, $"terminou às {jes.Relogio.Texto}");
        Assert.Contains(recomeco.Spool, s => s.Registros.Any(r => r.Contains("IEF272I") && r.Contains("STEP010")));

        // o mesmo arquivo de novo: o PLMVALID recusa (RC 8) e os passos seguintes não rodam
        var deNovo = jes.Submeter(Jcl(restart: false), "PLACA");
        await Esperar(deNovo);
        Assert.Equal("CC 0008", deNovo.Retcode);
    }

    private static string Jcl(bool restart) => string.Join('\n',
        $"//MULTAS   JOB (PLACA),'LOTE DAS MULTAS',CLASS=A,MSGCLASS=X{(restart ? ",RESTART=STEP020" : "")}",
        "//STEP010  EXEC PGM=PLMVALID",
        "//ENTRADA  DD DSN=PLACA.MULTAS.D261202,DISP=SHR",
        "//STEP020  EXEC PGM=PLMAPLIC,PARM='COMMIT=500',COND=(4,LT)",
        "//ENTRADA  DD DSN=PLACA.MULTAS.D261202,DISP=SHR",
        "//STEP030  EXEC PGM=PLMRELAT,COND=(4,LT)");

    private static async Task Esperar(Job job)
    {
        for (var i = 0; i < 600 && job.Status != "OUTPUT"; i++) await Task.Delay(100);
        Assert.Equal("OUTPUT", job.Status);
    }
}
