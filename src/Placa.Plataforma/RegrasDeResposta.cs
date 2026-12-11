namespace Placa.Plataforma;

/// <summary>
/// Uma regra de resposta de uma API do z/OS Connect: se o campo da resposta do programa tem este valor, a API responde este
/// status, com este corpo. O programa COBOL não sabe de HTTP: ele devolve um código de negócio (o retorno), e quem decide o
/// status é a API. Erro (o texto fixo do mapeamento) nulo quer dizer que o corpo são os campos da resposta, mapeados.
/// Valor nulo é a regra padrão (vale quando nenhuma outra vale).
/// </summary>
public sealed record RegraDeResposta(string Campo, long? Valor, int Status, string? Erro);

public static class RegrasDeResposta
{
    /// <summary>A API dos débitos (a DEB1): avaliadas em ordem, como no z/OS Connect.</summary>
    public static readonly RegraDeResposta[] Deb1 =
    [
        new("DEB1-RETORNO", 0, 200, null),
        new("DEB1-RETORNO", 1, 404, "placa não encontrada"),
        new("DEB1-RETORNO", null, 500, "a DEB1 devolveu um retorno que a API não conhece"),
    ];

    public static RegraDeResposta Escolher(IEnumerable<RegraDeResposta> regras, long retorno) =>
        regras.First(r => r.Valor is null || r.Valor == retorno);
}
