using Placa.Cdc;
using Placa.Plataforma;

namespace Placa.Tests;

/// <summary>O CDC: o que ele entende do log do PostgreSQL (test_decoding) e a cópia que fica atrás do "Db2" pelo atraso.</summary>
public class CdcTestes
{
    [Fact]
    public void Le_as_linhas_do_test_decoding_e_fica_so_com_as_tabelas_copiadas()
    {
        string[] linhas =
        [
            "BEGIN 771",
            "table public.licenciamentos: INSERT: id[bigint]:1 placa[character]:'PLA0A04' exercicio[integer]:2026 protocolo[text]:'LIC1' quando[timestamp with time zone]:'2026-12-06 10:00:00-03'",
            "table public.veiculos: UPDATE: placa[character]:'PLA0A04' renavam[character]:'40000418916' proprietario[text]:'ELISA D''AVILA' situacao[text]:'LICENC. ATRASADO' licenciado_ate[integer]:2026 pontos[integer]:0 multas_abertas[numeric]:0.00",
            "COMMIT 771",
            "BEGIN 772",
            "table public.debitos: DELETE: id[integer]:5",
            "table public.debitos: INSERT: id[integer]:9 placa[character]:'PLA1C21' tipo[character]:'CRED' exercicio[integer]:2025 valor[numeric]:-87.30 vencimento[integer]:20260101",
            "table public.veiculos, public.debitos, public.multas: TRUNCATE: restart_seqs",
            "COMMIT 772",
            "BEGIN 773",
            "table public.multas: INSERT: auto[character]:'A120300001' placa[character]:'PLA0A04' prefeitura[integer]:1 infracao[character]:'5452' valor[numeric]:88.38 pontos[integer]:3",
            "COMMIT 773",
        ];
        var t = LogDoPostgres.Agrupar(linhas, DateTimeOffset.UtcNow);
        Assert.Equal(2, t.Count);                                     // a 773 só mexe em multas: o CDC não copia
        var u = Assert.Single(t[0].Mudancas);
        Assert.Equal(('U', "veiculos"), (u.Op, u.Tabela));
        Assert.Equal("2026", u.Colunas["licenciado_ate"]);
        Assert.Equal("ELISA D'AVILA", u.Colunas["proprietario"]);
        Assert.Equal("LICENC. ATRASADO", u.Colunas["situacao"]);
        Assert.Equal(["D", "I", "T", "T"], t[1].Mudancas.Select(m => m.Op.ToString()));
        Assert.Equal("-87.30", t[1].Mudancas[1].Colunas["valor"]);
        Assert.Equal(["debitos", "debitos", "veiculos", "debitos"], t[1].Mudancas.Select(m => m.Tabela));
    }

    [Fact]
    public void Le_o_update_que_muda_a_chave_pela_tupla_nova()
    {
        var m = Assert.Single(LogDoPostgres.Ler(
            "table public.debitos: UPDATE: old-key: id[integer]:3 new-tuple: id[integer]:30 placa[character]:'PLA0A00' tipo[character]:'IPVA' exercicio[integer]:2026 valor[numeric]:400.00 vencimento[integer]:null"));
        Assert.Equal("30", m.Colunas["id"]);
        Assert.Null(m.Colunas["vencimento"]);
    }

    [Fact]
    public void Compactar_guarda_a_ultima_imagem_de_cada_linha_sem_passar_do_truncate()
    {
        Mudanca V(string placa, int pontos) => new("veiculos", 'U', new Dictionary<string, string?> { ["placa"] = placa, ["pontos"] = $"{pontos}" });
        var c = Placa.Cdc.Cdc.Compactar([V("A", 1), V("B", 1), V("A", 2), Mudanca.Truncar("veiculos"), V("A", 3)]);
        Assert.Equal(["B:1", "A:2", "T", "A:3"], c.Select(m => m.Op == 'T' ? "T" : $"{m.Colunas["placa"]}:{m.Colunas["pontos"]}"));
    }

    [Fact]
    public async Task A_copia_mostra_o_licenciamento_so_depois_do_atraso()
    {
        var db2 = new Db2EmMemoria();
        var copia = new CopiaEmMemoria();
        var cdc = new Placa.Cdc.Cdc(db2, copia, 600, "teste");
        using var parar = new CancellationTokenSource();
        _ = cdc.RodarAsync(parar.Token);
        var placa = Massa.Placa(4);                                   // licenciada até 2025
        await Esperar(async () => (await copia.LerAsync(placa))?.Veiculo.LicenciadoAte == 2025);

        await db2.LicenciarAsync(placa, 2026, "LIC-TESTE");
        Assert.Equal(2026, (await db2.VeiculoAsync(placa))!.LicenciadoAte);
        await Task.Delay(250);
        Assert.Equal(2025, (await copia.LerAsync(placa))!.Veiculo.LicenciadoAte);    // ainda a caminho
        await Esperar(async () => (await copia.LerAsync(placa))?.Veiculo.LicenciadoAte == 2026);

        var lido = (await copia.LerAsync(Massa.PlacaDoExemplo))!;
        Assert.Equal(1600.95m, lido.Debitos.Sum(d => d.Valor));       // os débitos chegaram na carga inicial, com o crédito
        parar.Cancel();
    }

    [Fact]
    public async Task O_commit_do_lote_chega_a_copia_e_o_rollback_nao()
    {
        var db2 = new Db2EmMemoria();
        var copia = new CopiaEmMemoria();
        var cdc = new Placa.Cdc.Cdc(db2, copia, 0, "teste");
        using var parar = new CancellationTokenSource();
        _ = cdc.RodarAsync(parar.Token);
        await Esperar(async () => await copia.LerAsync(Massa.Placa(0)) is not null);
        Multa M(int seq, int i) => new(seq, $"A{seq:000000000}", 1, Massa.Placa(i), 20261202, "5452", 88.38m, 3);

        await using (var u = await db2.IniciarAsync())
        {
            await u.AplicarMultasAsync([M(1, 10), M(2, 10)]);
            await u.CommitAsync();
        }
        await using (var u = await db2.IniciarAsync())
        {
            await u.AplicarMultasAsync([M(3, 11)]);
            await u.RollbackAsync();
        }
        await Esperar(async () => (await copia.LerAsync(Massa.Placa(10)))?.Veiculo.Pontos == 6);
        await Task.Delay(300);
        Assert.Equal(0, (await copia.LerAsync(Massa.Placa(11)))!.Veiculo.Pontos);
        parar.Cancel();
    }

    private static async Task Esperar(Func<Task<bool>> condicao)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await condicao()) return;
            await Task.Delay(50);
        }
        Assert.Fail("a cópia não chegou em 5 s");
    }
}
