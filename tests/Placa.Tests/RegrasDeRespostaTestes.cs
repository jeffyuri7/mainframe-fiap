using Placa.Plataforma;
using Xunit;

namespace Placa.Tests;

/// <summary>As regras de resposta da API dos débitos: o retorno do programa (um código de negócio) decide o status.</summary>
public class RegrasDeRespostaTestes
{
    [Theory]
    [InlineData(0, 200)]
    [InlineData(1, 404)]
    [InlineData(7, 500)]
    public void O_retorno_da_DEB1_decide_o_status(long retorno, int status) =>
        Assert.Equal(status, RegrasDeResposta.Escolher(RegrasDeResposta.Deb1, retorno).Status);

    [Fact]
    public void O_corpo_do_404_e_texto_fixo_do_mapeamento() =>
        Assert.Equal("placa não encontrada", RegrasDeResposta.Escolher(RegrasDeResposta.Deb1, 1).Erro);
}
