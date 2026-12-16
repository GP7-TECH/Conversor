using System.Globalization;
using System.Text;

namespace ConversorServidor.Motor;

/// <summary>Pequenas regras de texto que precisam bater com o comportamento do motor antigo (Python/Polars).</summary>
public static class Texto
{
    /// <summary>Quantidade de caracteres Unicode (não de unidades UTF-16), como o len() do Python.</summary>
    public static int Tamanho(string s)
    {
        var n = s.Length;
        for (var i = 0; i < s.Length - 1; i++)
        {
            if (char.IsHighSurrogate(s[i]) && char.IsLowSurrogate(s[i + 1]))
            {
                n--;
                i++;
            }
        }
        return n;
    }

    /// <summary>O \w do Python para texto: letra, número (qualquer categoria N) ou sublinhado.</summary>
    public static bool EhPalavra(Rune r)
    {
        if (r.Value == '_')
            return true;
        return Rune.GetUnicodeCategory(r) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => true,
            _ => false,
        };
    }

    /// <summary>Troca cada caractere fora do \w (e fora de <paramref name="permitidos"/>) por <paramref name="troca"/>.</summary>
    public static string TrocarNaoPalavra(string s, string troca, string permitidos = "")
    {
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes())
        {
            if (EhPalavra(r) || (r.IsBmp && permitidos.Contains((char)r.Value)))
                sb.Append(r.ToString());
            else
                sb.Append(troca);
        }
        return sb.ToString();
    }

    public static bool SoDigitosAscii(string s, int inicio = 0)
    {
        if (s.Length <= inicio)
            return false;
        for (var i = inicio; i < s.Length; i++)
            if (s[i] is < '0' or > '9')
                return false;
        return true;
    }

    public static string SoDigitos(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (c is >= '0' and <= '9')
                sb.Append(c);
        return sb.ToString();
    }
}
