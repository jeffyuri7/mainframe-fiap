using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Placa.Plataforma;

/// <summary>O mesmo JSON em todo o Placa: nomes em snake_case (ultimo_registro, tempo_ms...).</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Opcoes = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Texto(object? valor) => JsonSerializer.Serialize(valor, Opcoes);
}

public static class Br
{
    public static string Num(double x, int casas = 1) => x.ToString("F" + casas, CultureInfo.InvariantCulture).Replace('.', ',');

    /// <summary>"1.234,56": o valor em reais, como o app mostra.</summary>
    public static string Reais(decimal v) =>
        v.ToString("#,##0.00", CultureInfo.InvariantCulture).Replace(',', '_').Replace('.', ',').Replace('_', '.');

    public static string Hora() => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}

/// <summary>
/// As portas do Placa: as mesmas no Docker (dentro da rede) e no plano B (no localhost). Na máquina, o Docker expõe só o painel,
/// o z/OS Connect, o z/OSMF e a tela do RabbitMQ (para o Insomnia e para mostrar a fila).
/// </summary>
public static class Portas
{
    public const int Painel = 8084;
    public const int ZosConnect = 18481;     // as APIs do Placa (o z/OS Connect simulado)
    public const int Zosmf = 18482;          // a API de operação do mainframe (o z/OSMF simulado)
    public const int Gateway = 18483;        // a COMMAREA crua, em bytes (o caminho do adaptador feito à mão)
    public const int Gestao = 18489;         // o painel liga e desliga as decisões por aqui
    public const int Externos = 18484;       // a vistoria (ECV) e a gestão dos externos
    public const int Cdc = 18485;            // a leitura do app pela cópia de leitura (o CDC copia o Db2 para ela) e o estado do CDC
}

/// <summary>Os nomes das filas, no estilo do MQ (o RabbitMQ aceita pontos no nome).</summary>
public static class Filas
{
    public const string Licenciamento = "PLACA.LICENCIAMENTO";       // os pedidos de licenciamento, no ritmo do mainframe
    public const string PedidoCadNac = "CADNAC.PEDIDO";               // a transferência pergunta ao cadastro nacional
    public const string RespostaCadNac = "PLACA.CADNAC.RESPOSTA";     // a fila de resposta (o ReplyToQ)
    public static readonly string[] Todas = [Licenciamento, PedidoCadNac, RespostaCadNac];
}
