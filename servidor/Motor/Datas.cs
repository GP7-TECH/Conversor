namespace ConversorServidor.Motor;

/// <summary>
/// Reconhecimento de datas pelos mesmos formatos e regras do motor antigo (strptime do Polars/chrono):
/// dia, mês, hora, minuto e segundo com 1 ou 2 dígitos; ano com 1 a 4 dígitos (ou com sinal); espaço antes
/// de um número é aceito, sobra no fim não; segundo 60 vira o segundo seguinte.
/// </summary>
public static class Datas
{
    public static readonly string[] Formatos =
    [
        "%d/%m/%Y",
        "%d-%m-%Y",
        "%Y-%m-%d",
        "%d/%m/%Y %H:%M:%S",
        "%Y-%m-%d %H:%M:%S",
        "%d-%m-%Y %H:%M:%S",
        "%d/%m/%y",
    ];

    public static DateTime? Ler(string? texto, string formato)
    {
        if (texto is null)
            return null;
        int? ano = null, mes = null, dia = null, hora = null, minuto = null, segundo = null;
        var s = texto.AsSpan();
        for (var i = 0; i < formato.Length; i++)
        {
            var c = formato[i];
            if (c == '%' && i + 1 < formato.Length)
            {
                var campo = formato[++i];
                s = s.TrimStart();
                long valor;
                if (campo == 'Y')
                {
                    if (s.Length > 0 && (s[0] == '-' || s[0] == '+'))
                    {
                        var sinal = s[0] == '-' ? -1 : 1;
                        if (!Numero(ref s, 1, int.MaxValue, out valor))
                            return null;
                        valor *= sinal;
                    }
                    else if (!Numero(ref s, 0, 4, out valor))
                        return null;
                    if (valor is < 1 or > 9999)
                        return null;
                    ano = (int)valor;
                    continue;
                }
                if (!Numero(ref s, 0, 2, out valor))
                    return null;
                switch (campo)
                {
                    case 'y': ano = valor < 70 ? 2000 + (int)valor : 1900 + (int)valor; break;
                    case 'm': mes = (int)valor; break;
                    case 'd': dia = (int)valor; break;
                    case 'H': hora = (int)valor; break;
                    case 'M': minuto = (int)valor; break;
                    case 'S': segundo = (int)valor; break;
                }
            }
            else if (c == ' ')
            {
                s = s.TrimStart();
            }
            else
            {
                if (s.Length == 0 || s[0] != c)
                    return null;
                s = s[1..];
            }
        }
        if (s.Length > 0 || ano is null || mes is null || dia is null)
            return null;
        if (mes is < 1 or > 12 || dia < 1 || dia > DateTime.DaysInMonth(ano.Value, mes.Value))
            return null;
        int h = hora ?? 0, m = minuto ?? 0, seg = segundo ?? 0;
        if (h > 23 || m > 59 || seg > 60)
            return null;
        var extra = seg == 60 ? 1 : 0;
        try
        {
            return new DateTime(ano.Value, mes.Value, dia.Value, h, m, seg - extra).AddSeconds(extra);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    // Lê de 1 até maxDigitos dígitos ASCII a partir de s[inicio]; avança s.
    private static bool Numero(ref ReadOnlySpan<char> s, int inicio, int maxDigitos, out long valor)
    {
        valor = 0;
        var i = inicio;
        var lidos = 0;
        while (i < s.Length && lidos < maxDigitos && s[i] is >= '0' and <= '9')
        {
            if (valor > long.MaxValue / 10 - 10)
                return false;
            valor = valor * 10 + (s[i] - '0');
            i++;
            lidos++;
        }
        if (lidos == 0)
            return false;
        s = s[i..];
        return true;
    }

    /// <summary>Fração dos valores (já sem espaços nas pontas) que o melhor formato reconhece.</summary>
    public static double PctData(IReadOnlyList<string> naoVazios)
    {
        if (naoVazios.Count == 0)
            return 0;
        var melhor = 0.0;
        foreach (var f in Formatos)
        {
            var ok = 0;
            foreach (var v in naoVazios)
                if (Ler(v, f) is not null)
                    ok++;
            melhor = Math.Max(melhor, (double)ok / naoVazios.Count);
        }
        return melhor;
    }

    /// <summary>Todas à meia-noite? Usa o primeiro formato que reconhece ao menos metade dos valores.</summary>
    public static bool TodasMeiaNoite(IReadOnlyList<string> naoVazios)
    {
        foreach (var f in Formatos)
        {
            var lidas = new List<DateTime>();
            foreach (var v in naoVazios)
                if (Ler(v, f) is { } d)
                    lidas.Add(d);
            if (lidas.Count == 0 || (double)lidas.Count / naoVazios.Count < 0.5)
                continue;
            return lidas.All(d => d.TimeOfDay == TimeSpan.Zero);
        }
        return true;
    }

    /// <summary>Converte a coluna inteira pelo formato que reconhece mais valores (empate: o primeiro da lista).</summary>
    public static DateTime?[] ConverterColuna(string?[] valores)
    {
        DateTime?[]? melhor = null;
        var melhorTaxa = -1;
        foreach (var f in Formatos)
        {
            var saida = new DateTime?[valores.Length];
            var ok = 0;
            for (var i = 0; i < valores.Length; i++)
            {
                saida[i] = Ler(valores[i], f);
                if (saida[i] is not null)
                    ok++;
            }
            if (ok > melhorTaxa)
            {
                melhorTaxa = ok;
                melhor = saida;
            }
        }
        return melhor ?? new DateTime?[valores.Length];
    }
}
