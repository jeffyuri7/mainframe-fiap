using System.Text.Json.Nodes;
using Placa.Plataforma;

namespace Placa.Tests;

/// <summary>O registro do mainframe: o EBCDIC, o COMP-3 e o copybook (o contrato que o z/OS Connect usa para gerar o JSON).</summary>
public class RegistroTestes
{
    [Fact]
    public void Ebcdic_037_o_zero_e_F0_e_o_A_e_C1()
    {
        Assert.Equal("F0 C1", Ebcdic.Hex(Ebcdic.Bytes("0A")));
        Assert.Equal("PLA1C21", Ebcdic.Texto(Ebcdic.Bytes("PLA1C21")));
    }

    [Theory]
    [InlineData("1234.56", "00 01 23 45 6C")]
    [InlineData("-87.30", "00 00 08 73 0D")]
    [InlineData("0", "00 00 00 00 0C")]
    public void Comp3_compacta_dois_digitos_por_byte_e_o_sinal_no_fim(string valor, string hex)
    {
        var v = decimal.Parse(valor, System.Globalization.CultureInfo.InvariantCulture);
        var b = Comp3.Compactar(v, digitos: 9, escala: 2);
        Assert.Equal(hex, Ebcdic.Hex(b));
        Assert.Equal(v, Comp3.Descompactar(b, 2));
    }

    [Fact]
    public void Comp3_ignorar_o_sinal_transforma_o_credito_em_debito()
    {
        var credito = Comp3.Compactar(-87.30m, 9, 2);
        Assert.Equal(87.30m, Comp3.DescompactarSemSinal(credito, 2));
    }

    [Fact]
    public void Comp3_com_meio_byte_invalido_e_o_S0C7()
    {
        Assert.Throws<DadoInvalido>(() => Comp3.Descompactar([0x00, 0x01, 0x23, 0x45, 0x65], 2));        // sinal 5: não existe
        Assert.Throws<DadoInvalido>(() => Comp3.Descompactar([0x40, 0x40, 0x40, 0x40, 0x40], 2));        // espaços em EBCDIC
    }

    [Fact]
    public void Copybook_DEB1_tem_157_bytes_e_o_OCCURS_DEPENDING_ON()
    {
        var cb = Copybook.Carregar("DEB1");
        Assert.Equal(157, cb.Tamanho);
        var debito = cb.Achar("DEB1-DEBITO");
        Assert.Equal(5, debito.OccursMax);
        Assert.Equal("DEB1-QTD-DEBITOS", debito.DependeDe);
    }

    [Fact]
    public void Copybook_ida_e_volta_pelo_JSON_respeita_a_quantidade_de_debitos()
    {
        var cb = Copybook.Carregar("DEB1");
        var json = new JsonObject
        {
            ["retorno"] = 0, ["renavam"] = 12345678901, ["proprietario"] = "MARIA DA SILVA", ["qtd_debitos"] = 2,
            ["debito"] = new JsonArray(
                new JsonObject { ["tipo"] = "IPVA", ["exercicio"] = 2026, ["valor"] = 1234.56m, ["vencimento"] = 20260315 },
                new JsonObject { ["tipo"] = "CRED", ["exercicio"] = 2025, ["valor"] = -87.30m, ["vencimento"] = 20251231 }),
        };
        var bytes = cb.DeJson(json, grupo: "DEB1-RESPOSTA");
        Assert.Equal(157, bytes.Length);
        var volta = cb.ParaJson(bytes, "DEB1-RESPOSTA");
        var debitos = volta["debito"]!.AsArray();
        Assert.Equal(2, debitos.Count);                                   // só as ocorrências que a QTD diz, não as 5
        Assert.Equal(-87.30m, debitos[1]!["valor"]!.GetValue<decimal>());
        Assert.Equal("MARIA DA SILVA", volta["proprietario"]!.GetValue<string>());
    }
}
