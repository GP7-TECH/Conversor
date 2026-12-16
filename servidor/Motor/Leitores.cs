using System.Globalization;
using System.Text;
using ExcelDataReader;

namespace ConversorServidor.Motor;

/// <summary>
/// Leitura de CSV e Excel como texto, com as mesmas regras do motor antigo (Polars + calamine): o que vira
/// nome de coluna, como um número ou data do Excel vira texto, quais linhas e colunas entram.
/// </summary>
public static class Leitores
{
    public static readonly string[] ExtensoesExcel = [".xlsx", ".xlsm", ".xls", ".xlsb"];
    public static readonly string[] Extensoes = [".csv", .. ExtensoesExcel];

    static Leitores() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static TabelaBruta Ler(string nomeArquivo, byte[] conteudo)
    {
        var ext = Path.GetExtension(nomeArquivo).ToLowerInvariant();
        if (ExtensoesExcel.Contains(ext))
            return LerExcel(conteudo);
        if (ext == ".csv")
            return LerCsv(conteudo);
        throw new FormatException($"Extensão não suportada: {ext}");
    }

    // ================================================================== encoding

    private const double LimiarCoerencia = 0.98;

    // cp1252 (Windows-1252): 0x80-0x9F com os caracteres do Windows; 5 posições sem caractere viram U+FFFD.
    private static readonly char[] Cp1252Alto =
    [
        '€', '�', '‚', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', 'Š',
        '‹', 'Œ', '�', 'Ž', '�', '�', '‘', '’', '“', '”', '•',
        '–', '—', '˜', '™', 'š', '›', 'œ', '�', 'ž', 'Ÿ',
    ];

    public static string DecodificarCp1252(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            chars[i] = b is >= 0x80 and <= 0x9F ? Cp1252Alto[b - 0x80] : (char)b;
        }
        return new string(chars);
    }

    private static double Coerencia(string texto)
    {
        if (texto.Length == 0)
            return 1;
        var ruido = 0;
        foreach (var c in texto)
            if (c == '�' || (c < 32 && c is not ('\t' or '\r' or '\n')))
                ruido++;
        return Math.Max(0, 1 - (double)ruido / texto.Length);
    }

    /// <summary>
    /// "utf-8-sig", "utf-8", "cp1252" ou "latin1". cp1252 decodifica quase tudo sem erro, então a ordem é:
    /// BOM; UTF-8 estrito (ASCII puro fica cp1252, padrão dos exports BR); cp1252 coerente; latin1.
    /// </summary>
    public static string DetectarEncoding(ReadOnlySpan<byte> bytes)
    {
        var amostra = bytes[..Math.Min(bytes.Length, 1_000_000)];
        if (amostra.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            return "utf-8-sig";
        try
        {
            new UTF8Encoding(false, true).GetCharCount(amostra);
            foreach (var b in amostra)
                if (b >= 0x80)
                    return "utf-8";
            return "cp1252";
        }
        catch (DecoderFallbackException)
        {
        }
        return Coerencia(DecodificarCp1252(amostra)) >= LimiarCoerencia ? "cp1252" : "latin1";
    }

    public static string Decodificar(byte[] bytes, string encoding) => encoding switch
    {
        "utf-8-sig" => Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3),
        "utf-8" => Encoding.UTF8.GetString(bytes),
        "cp1252" => DecodificarCp1252(bytes),
        _ => Encoding.Latin1.GetString(bytes),
    };

    // ================================================================== delimitador

    private static readonly char[] Candidatos = [';', ',', '\t', '|'];   // ';' primeiro: padrão BR/SAP

    /// <summary>Quebra de linha como o str.splitlines() do Python.</summary>
    public static List<string> Linhas(string texto)
    {
        var linhas = new List<string>();
        var inicio = 0;
        for (var i = 0; i < texto.Length; i++)
        {
            var c = texto[i];
            if (c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or (char)0x2028 or (char)0x2029)
            {
                linhas.Add(texto[inicio..i]);
                if (c == '\r' && i + 1 < texto.Length && texto[i + 1] == '\n')
                    i++;
                inicio = i + 1;
            }
        }
        if (inicio < texto.Length)
            linhas.Add(texto[inicio..]);
        return linhas;
    }

    // Campos de uma linha como o csv.reader do Python (aspas só abrem no início do campo).
    private static int ContarCampos(string linha, char sep)
    {
        var campos = 1;
        var estado = 0;   // 0 início de campo, 1 campo comum, 2 entre aspas, 3 aspas dentro de aspas
        foreach (var c in linha)
        {
            switch (estado)
            {
                case 0:
                    if (c == '"') estado = 2;
                    else if (c == sep) campos++;
                    else estado = 1;
                    break;
                case 1:
                    if (c == sep) { campos++; estado = 0; }
                    break;
                case 2:
                    if (c == '"') estado = 3;
                    break;
                case 3:
                    if (c == '"') estado = 2;
                    else if (c == sep) { campos++; estado = 0; }
                    else estado = 1;
                    break;
            }
        }
        return campos;
    }

    public static char DetectarDelimitador(string texto)
    {
        var linhas = Linhas(texto).Where(l => l.Trim().Length > 0).Take(20).ToList();
        if (linhas.Count == 0)
            return ';';
        char? melhor = null;
        (double Consistencia, int Colunas) chaveMelhor = (-1, -1);
        foreach (var sep in Candidatos)
        {
            var contagens = linhas.Select(l => ContarCampos(l, sep)).ToList();
            // Mais frequente; no empate, o que apareceu primeiro (Counter.most_common).
            var grupos = contagens.GroupBy(x => x).Select(g => (Colunas: g.Key, Freq: g.Count(), Primeiro: contagens.IndexOf(g.Key)))
                .OrderByDescending(g => g.Freq).ThenBy(g => g.Primeiro).First();
            if (grupos.Colunas <= 1)
                continue;
            var chave = ((double)grupos.Freq / contagens.Count, grupos.Colunas);
            if (chave.CompareTo(chaveMelhor) > 0)
            {
                chaveMelhor = chave;
                melhor = sep;
            }
        }
        return melhor ?? ';';
    }

    // ================================================================== CSV

    /// <summary>
    /// CSV como o Polars lia: campo vazio é nulo ("" entre aspas é texto vazio), linha em branco vira uma linha
    /// de nulos, linha com campos a mais é cortada e com campos a menos é completada com nulos.
    /// </summary>
    public static TabelaBruta LerCsv(byte[] conteudo)
    {
        var texto = Decodificar(conteudo, DetectarEncoding(conteudo));
        var sep = DetectarDelimitador(texto);
        var registros = Registros(texto, sep);
        if (registros.Count == 0)
            throw new FormatException("Falha ao ler CSV: arquivo vazio.");

        var cabecalho = registros[0];
        var tabela = new TabelaBruta();
        var vistos = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var campo in cabecalho)
        {
            var nome = campo ?? "";
            if (vistos.TryGetValue(nome, out var k))
            {
                vistos[nome] = k + 1;
                nome = $"{nome}_duplicated_{k - 1}";
            }
            else
                vistos[nome] = 1;
            tabela.Colunas.Add(nome);
        }
        var linhas = registros.Count - 1;
        foreach (var _ in tabela.Colunas)
            tabela.Valores.Add(new string?[linhas]);
        for (var r = 0; r < linhas; r++)
        {
            var reg = registros[r + 1];
            for (var c = 0; c < tabela.Colunas.Count && c < reg.Count; c++)
                tabela.Valores[c][r] = reg[c];
        }
        tabela.LinhaOriginal = Enumerable.Range(0, linhas).ToArray();
        return tabela;
    }

    private static List<List<string?>> Registros(string texto, char sep)
    {
        var registros = new List<List<string?>>();
        var atual = new List<string?>();
        var campo = new StringBuilder();
        var i = 0;
        var n = texto.Length;
        var entreAspas = false;
        var campoComAspas = false;
        var inicioDeCampo = true;
        var linhaVazia = true;

        void FecharCampo()
        {
            atual.Add(campo.Length == 0 && !campoComAspas ? null : campo.ToString());
            campo.Clear();
            campoComAspas = false;
            inicioDeCampo = true;
        }

        while (i < n)
        {
            var c = texto[i];
            if (entreAspas)
            {
                if (c == '"')
                {
                    if (i + 1 < n && texto[i + 1] == '"')
                    {
                        campo.Append('"');
                        i += 2;
                        continue;
                    }
                    entreAspas = false;
                }
                else
                    campo.Append(c);
                i++;
                continue;
            }
            if (c == '"' && inicioDeCampo)
            {
                entreAspas = true;
                campoComAspas = true;
                inicioDeCampo = false;
                linhaVazia = false;
                i++;
                continue;
            }
            if (c == sep)
            {
                FecharCampo();
                linhaVazia = false;
                i++;
                continue;
            }
            if (c == '\n' || (c == '\r' && i + 1 < n && texto[i + 1] == '\n'))
            {
                if (linhaVazia && campo.Length == 0)
                    registros.Add([]);
                else
                {
                    FecharCampo();
                    registros.Add(atual);
                }
                atual = [];
                campo.Clear();
                campoComAspas = false;
                inicioDeCampo = true;
                linhaVazia = true;
                i += c == '\r' ? 2 : 1;
                continue;
            }
            campo.Append(c);
            inicioDeCampo = false;
            linhaVazia = false;
            i++;
        }
        if (!linhaVazia || campo.Length > 0)
        {
            FecharCampo();
            registros.Add(atual);
        }
        return registros;
    }

    // ================================================================== Excel

    /// <summary>
    /// Primeira planilha, como o calamine entregava: começa na primeira linha com conteúdo (o cabeçalho), sem
    /// linhas vazias e sem colunas que não têm nem cabeçalho nem dado. Número vira texto com até 9 casas
    /// ("1234", "0.3"); data vira "AAAA-MM-DD HH:MM:SS"; booleano vira "true"/"false".
    /// </summary>
    public static TabelaBruta LerExcel(byte[] conteudo)
    {
        var linhas = new List<object?[]>();
        using (var stream = new MemoryStream(conteudo))
        using (var reader = ExcelReaderFactory.CreateReader(stream))
        {
            while (reader.Read())
            {
                var valores = new object?[reader.FieldCount];
                for (var c = 0; c < valores.Length; c++)
                {
                    var v = reader.GetValue(c);
                    valores[c] = v is string { Length: 0 } or DBNull ? null : v;
                }
                linhas.Add(valores);
            }
        }

        var tabela = new TabelaBruta();
        var naoVazias = linhas.Where(l => l.Any(v => v is not null)).ToList();
        if (naoVazias.Count == 0)
            return tabela;

        var cabecalho = naoVazias[0];
        var dados = naoVazias.Skip(1).ToList();
        var largura = naoVazias.Max(l => l.Length);
        var vistos = new HashSet<string>(StringComparer.Ordinal);
        var colunas = new List<int>();
        for (var c = 0; c < largura; c++)
        {
            var titulo = c < cabecalho.Length ? cabecalho[c] : null;
            if (titulo is DateTime)
                titulo = null;   // data no cabeçalho não vira nome de coluna
            if (titulo is null && dados.All(l => c >= l.Length || l[c] is null))
                continue;   // coluna sem cabeçalho e sem dado
            colunas.Add(c);
            var nome = titulo is null ? $"__UNNAMED__{c}" : Celula(titulo)!;
            var unico = nome;
            for (var k = 1; !vistos.Add(unico); k++)
                unico = $"{nome}_{k}";
            tabela.Colunas.Add(unico);
        }
        foreach (var _ in colunas)
            tabela.Valores.Add(new string?[dados.Count]);
        for (var r = 0; r < dados.Count; r++)
            for (var k = 0; k < colunas.Count; k++)
            {
                var c = colunas[k];
                tabela.Valores[k][r] = c < dados[r].Length ? Celula(dados[r][c]) : null;
            }
        tabela.LinhaOriginal = Enumerable.Range(0, dados.Count).ToArray();
        return tabela;
    }

    public static string? Celula(object? v) => v switch
    {
        null => null,
        string s => s,
        double d => Numero(d),
        float f => Numero(f),
        int or long or short or byte or decimal => Convert.ToString(v, CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        DateTime d => DataExcel(d),
        TimeSpan t => DataExcel(new DateTime(1899, 12, 31).Add(t)),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture),
    };

    public static string Numero(double d)
    {
        var s = d.ToString("F9", CultureInfo.InvariantCulture);
        return s.Contains('.') ? s.TrimEnd('0').TrimEnd('.') : s;
    }

    private static string DataExcel(DateTime d)
    {
        // Antes de 01/03/1900 o calamine conta a partir de 31/12/1899 (o Excel tem o falso 29/02/1900).
        if (d < new DateTime(1900, 3, 1))
            d = d.AddDays(1);
        var ms = d.Millisecond;
        var s = d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return ms == 0 ? s : $"{s}.{ms:000}";
    }
}
