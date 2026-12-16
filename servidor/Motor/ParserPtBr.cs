using System.Text.RegularExpressions;

namespace ConversorServidor.Motor;

/// <summary>
/// Parser numérico brasileiro (PT-BR/SAP). Resolve "6.000 é milhar (BR) ou decimal (ISO)?" em três fases:
/// A) classifica a FORMA de cada valor; B) decide a convenção da COLUNA inteira (uma vírgula ou um milhar de
/// 2+ grupos em qualquer valor prova BR); C) monta uma string decimal canônica ("6000.50", nunca double),
/// que o Postgres converte para NUMERIC/INTEGER sem perder precisão.
/// </summary>
public static partial class ParserPtBr
{
    // Milhar '.' bem formado + decimal ',' OU dígitos sem separador de milhar (export de largura fixa
    // "00000075165,00").
    [GeneratedRegex(@"^(?:\d{1,3}(?:\.\d{3})*|\d+),\d+\z", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalVirgula();

    [GeneratedRegex(@"^\d+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Inteiro();

    // 2+ grupos de milhar de 3 dígitos, sem vírgula: só pode ser BR.
    [GeneratedRegex(@"^\d{1,3}(\.\d{3}){2,}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MultiPonto();

    // Um ponto e exatamente 3 dígitos depois: ambíguo no valor isolado.
    [GeneratedRegex(@"^\d{1,3}\.\d{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PontoTres();

    // Um ponto e outra quantidade de dígitos: só pode ser decimal ISO.
    [GeneratedRegex(@"^\d+\.\d+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PontoOutro();

    // Moeda, percentual e espaços saem antes da classificação (inclusive o "R" em qualquer posição,
    // como no motor antigo).
    [GeneratedRegex(@"[R\$€%\s]", RegexOptions.CultureInvariant)]
    private static partial Regex Simbolos();

    /// <summary>Núcleo (sem sinal e sem símbolos) e se o valor é negativo ("5-" do SAP, "(5)" ou "-5").</summary>
    public static (string? Nucleo, bool Negativo) Nucleo(string? bruto)
    {
        if (bruto is null)
            return (null, false);
        var v = bruto.Trim();
        var terminaMenos = v.EndsWith('-');
        var parenteses = v.StartsWith('(') && v.EndsWith(')');
        var comecaMenos = v.StartsWith('-');
        string semSinal;
        if (terminaMenos)
            semSinal = v[..^1];
        else if (parenteses)
            semSinal = v.Length >= 2 ? v.Substring(1, v.Length - 2) : "";
        else if (comecaMenos)
            semSinal = v[1..];
        else
            semSinal = v;
        return (Simbolos().Replace(semSinal.Trim(), ""), terminaMenos || parenteses || comecaMenos);
    }

    /// <summary>Fase A: a forma do valor, a partir do núcleo já calculado (null = célula nula).</summary>
    public static Forma Classificar(string? nucleo)
    {
        if (nucleo is null || nucleo.Length == 0)
            return Forma.EMPTY;
        var minusculo = nucleo.ToLowerInvariant();
        if (minusculo is "nan" or "none" or "null" or "-" or "--")
            return Forma.EMPTY;
        if (Inteiro().IsMatch(nucleo))
            return Forma.INTEGER_PLAIN;
        if (nucleo.Contains(','))
            return DecimalVirgula().IsMatch(nucleo) ? Forma.DECIMAL_COMMA : Forma.MALFORMED;
        var pontos = 0;
        foreach (var c in nucleo)
            if (c == '.')
                pontos++;
        if (pontos >= 2)
            return MultiPonto().IsMatch(nucleo) ? Forma.MULTI_DOT_GROUPED : Forma.MALFORMED;
        if (pontos == 1)
        {
            if (PontoTres().IsMatch(nucleo))
                return Forma.SINGLE_DOT_3DIGITS;
            return PontoOutro().IsMatch(nucleo) ? Forma.SINGLE_DOT_OTHER_DIGITS : Forma.MALFORMED;
        }
        return Forma.NOT_NUMERIC_SHAPED;
    }

    /// <summary>Fase B: convenção da coluna a partir das formas dos valores não vazios.</summary>
    public static Convencao ConvencaoDaColuna(IEnumerable<Forma> formas, Limiares? limiares = null)
    {
        limiares ??= Limiares.Padrao;
        bool br = false, iso = false, candidato = false;
        foreach (var f in formas)
        {
            switch (f)
            {
                case Forma.DECIMAL_COMMA or Forma.MULTI_DOT_GROUPED:
                    br = true;
                    break;
                case Forma.SINGLE_DOT_OTHER_DIGITS:
                    iso = true;
                    break;
                case Forma.SINGLE_DOT_3DIGITS or Forma.INTEGER_PLAIN:
                    candidato = true;
                    break;
            }
        }
        if (br && iso)
            return Convencao.CONFLICT;
        if (br)
            return Convencao.BR;
        if (iso)
            return Convencao.ISO;
        if (candidato)
            return limiares.ResolverDesconhecidaComoBr ? Convencao.BR : Convencao.UNKNOWN;
        return Convencao.UNKNOWN;
    }

    /// <summary>Fase C: string decimal canônica (ex.: "-1234.56"), ou null se a forma não é número.</summary>
    public static string? Normalizar(Forma forma, string? nucleo, bool negativo, Convencao convencao)
    {
        if (nucleo is null)
            return null;
        string? resultado;
        switch (forma)
        {
            case Forma.INTEGER_PLAIN:
                resultado = nucleo.TrimStart('0');
                if (resultado.Length == 0)
                    resultado = "0";
                break;
            case Forma.DECIMAL_COMMA or Forma.MULTI_DOT_GROUPED:
                resultado = nucleo.Replace(".", "");
                var virgula = resultado.IndexOf(',');
                if (virgula >= 0)
                    resultado = string.Concat(resultado.AsSpan(0, virgula), ".", resultado.AsSpan(virgula + 1));
                break;
            case Forma.SINGLE_DOT_OTHER_DIGITS:
                resultado = nucleo;
                break;
            case Forma.SINGLE_DOT_3DIGITS:
                resultado = convencao switch
                {
                    Convencao.BR => nucleo.Replace(".", ""),
                    Convencao.ISO => nucleo,
                    _ => null,
                };
                break;
            default:
                resultado = null;
                break;
        }
        if (resultado is null)
            return null;
        return negativo && resultado != "0" ? "-" + resultado : resultado;
    }

    /// <summary>Núcleo, sinal e forma de todos os valores de uma coluna (calculado uma vez por arquivo).</summary>
    public sealed class Analise
    {
        public required string?[] Nucleos { get; init; }
        public required bool[] Negativos { get; init; }
        public required Forma[] Formas { get; init; }

        public static Analise De(string?[] valores)
        {
            var n = valores.Length;
            var nucleos = new string?[n];
            var negativos = new bool[n];
            var formas = new Forma[n];
            for (var i = 0; i < n; i++)
            {
                (nucleos[i], negativos[i]) = Nucleo(valores[i]);
                formas[i] = Classificar(nucleos[i]);
            }
            return new Analise { Nucleos = nucleos, Negativos = negativos, Formas = formas };
        }

        public string?[] Normalizados(Convencao convencao)
        {
            var saida = new string?[Formas.Length];
            for (var i = 0; i < saida.Length; i++)
                saida[i] = Normalizar(Formas[i], Nucleos[i], Negativos[i], convencao);
            return saida;
        }
    }
}
