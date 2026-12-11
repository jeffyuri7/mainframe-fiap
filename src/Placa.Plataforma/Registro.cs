using System.Globalization;
using System.Text;

namespace Placa.Plataforma;

/// <summary>
/// O EBCDIC do mainframe: aqui, o CCSID 037, um dos que a IBM lista para o Brasil (há também o 1140, o 037 com o euro, e a antiga
/// página 275, só do Brasil). O .NET a traz no CodePagesEncodingProvider. No EBCDIC, o '0' é X'F0' e o 'A' é X'C1' (no ASCII, X'30' e X'41').
/// </summary>
public static class Ebcdic
{
    public static readonly Encoding Cp037;

    static Ebcdic()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp037 = Encoding.GetEncoding(37);
    }

    public static byte[] Bytes(string s) => Cp037.GetBytes(s);
    public static string Texto(ReadOnlySpan<byte> b) => Cp037.GetString(b);

    /// <summary>"C1 C2 F0": os bytes em hexadecimal, como um dump do mainframe.</summary>
    public static string Hex(ReadOnlySpan<byte> b) => string.Join(' ', b.ToArray().Select(x => x.ToString("X2")));
}

/// <summary>O dado do registro não é o que o leiaute diz (no mainframe, o abend S0C7: data exception).</summary>
public sealed class DadoInvalido(string msg) : Exception(msg);

/// <summary>
/// O decimal compactado (USAGE COMP-3, ou PACKED-DECIMAL): dois dígitos por byte e, no último meio byte, o sinal:
/// C positivo, D negativo, F sem sinal. PIC S9(7)V99 COMP-3 tem 9 dígitos e ocupa 5 bytes; o V é a vírgula implícita (não ocupa espaço).
/// 1.234,56 vira 00 01 23 45 6C; −87,30 vira 00 00 08 73 0D.
/// </summary>
public static class Comp3
{
    public static int Tamanho(int digitos) => digitos / 2 + 1;

    public static byte[] Compactar(decimal valor, int digitos, int escala, bool comSinal = true)
    {
        var inteiro = decimal.Truncate(Math.Abs(valor) * Pow10(escala));
        var txt = inteiro.ToString(CultureInfo.InvariantCulture);
        var nBytes = Tamanho(digitos);
        var nibbles = nBytes * 2 - 1;
        if (txt.Length > nibbles) throw new DadoInvalido($"{valor} não cabe em {digitos} dígitos");
        txt = txt.PadLeft(nibbles, '0');
        var sinal = !comSinal ? 0xF : valor < 0 ? 0xD : 0xC;
        var b = new byte[nBytes];
        for (var i = 0; i < nBytes; i++)
        {
            var alto = txt[2 * i] - '0';
            var baixo = 2 * i + 1 < nibbles ? txt[2 * i + 1] - '0' : sinal;
            b[i] = (byte)((alto << 4) | baixo);
        }
        return b;
    }

    public static decimal Descompactar(ReadOnlySpan<byte> b, int escala)
    {
        decimal n = 0;
        for (var i = 0; i < b.Length; i++)
        {
            var alto = b[i] >> 4;
            var baixo = b[i] & 0xF;
            if (alto > 9) throw new DadoInvalido($"meio byte {alto:X} não é dígito (S0C7)");
            n = n * 10 + alto;
            if (i < b.Length - 1)
            {
                if (baixo > 9) throw new DadoInvalido($"meio byte {baixo:X} não é dígito (S0C7)");
                n = n * 10 + baixo;
            }
            else
            {
                var negativo = baixo is 0xD or 0xB;
                if (!negativo && baixo is not (0xC or 0xF or 0xA or 0xE)) throw new DadoInvalido($"sinal {baixo:X} inválido (S0C7)");
                n /= Pow10(escala);
                return negativo ? -n : n;
            }
        }
        throw new DadoInvalido("campo vazio");
    }

    /// <summary>O erro clássico de quem lê à mão: os dígitos certos, o sinal ignorado.</summary>
    public static decimal DescompactarSemSinal(ReadOnlySpan<byte> b, int escala) => Math.Abs(Descompactar(b, escala));

    private static decimal Pow10(int n)
    {
        decimal r = 1;
        for (var i = 0; i < n; i++) r *= 10;
        return r;
    }
}
