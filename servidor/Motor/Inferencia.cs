using System.Globalization;
using System.Text.RegularExpressions;

namespace ConversorServidor.Motor;

/// <summary>
/// Perfil da coluna e árvore de decisão de tipo. Guiada pelos VALORES; o nome da coluna só desempata
/// (0/1 booleano e código com zero à esquerda). CPF/CNPJ/EAN são reconhecidos pelo dígito verificador.
/// </summary>
public static partial class Inferencia
{
    private const int MaxAmostraChecksum = 5000;
    private const double LimiarComprimentoConsistente = 0.98;
    // CPF/CNPJ têm dois dígitos verificadores (~0,8% passam por acaso); EAN tem um só (~10%).
    private const double LimiarChecksumCpfCnpj = 0.10;
    private const double LimiarChecksumEan = 0.50;
    private const double LimiarCardinalidadeIdentificador = 0.5;

    private static readonly string[][] ParesBooleanos =
    [
        ["s", "n"],
        ["sim", "nao", "não"],
        ["true", "false"],
        ["verdadeiro", "falso"],
        ["y", "n"],
    ];

    private static readonly string[] PrefixosBooleanos = ["ativo", "flag", "possui", "indicador", "is_", "tem_"];

    [GeneratedRegex(@"^0\d", RegexOptions.CultureInvariant)]
    private static partial Regex ZeroAEsquerda();

    [GeneratedRegex("[A-Za-z]", RegexOptions.CultureInvariant)]
    private static partial Regex Letra();

    [GeneratedRegex(@"(^|_)(cod(igo)?|unb|pag|oper)($|_)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrefixoCodigo();

    [GeneratedRegex(@"\.(\d+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex CasasDecimais();

    // ------------------------------------------------------------------ perfil

    public static PerfilColuna Perfilar(string nome, string?[] valores, Forma[] formas)
    {
        var p = new PerfilColuna { Nome = nome, Total = valores.Length };
        var naoVazios = new List<string>();
        var formasNaoVazias = new List<Forma>();
        for (var i = 0; i < valores.Length; i++)
        {
            var v = valores[i];
            if (v is null)
            {
                p.Nulos++;
                continue;
            }
            var limpo = v.Trim();
            if (limpo.Length == 0)
            {
                p.Brancos++;
                continue;
            }
            naoVazios.Add(limpo);
            formasNaoVazias.Add(formas[i]);
        }
        if (naoVazios.Count == 0)
            return p;

        var n = (double)naoVazios.Count;
        p.Distintos = naoVazios.Distinct(StringComparer.Ordinal).Count();
        p.MenorTamanho = naoVazios.Min(Texto.Tamanho);
        p.MaiorTamanho = naoVazios.Max(Texto.Tamanho);
        p.TemZeroAEsquerda = naoVazios.Any(v => ZeroAEsquerda().IsMatch(v));
        p.TemLetra = naoVazios.Any(v => Letra().IsMatch(v));
        p.PctNumerico = formasNaoVazias.Count(f => f is Forma.INTEGER_PLAIN or Forma.DECIMAL_COMMA
            or Forma.MULTI_DOT_GROUPED or Forma.SINGLE_DOT_OTHER_DIGITS or Forma.SINGLE_DOT_3DIGITS) / n;
        p.PctInteiro = formasNaoVazias.Count(f => f == Forma.INTEGER_PLAIN) / n;
        p.PctDecimal = formasNaoVazias.Count(f => f is Forma.DECIMAL_COMMA or Forma.SINGLE_DOT_OTHER_DIGITS) / n;
        p.PctBooleano = PctBooleano(naoVazios);
        p.Amostra = naoVazios.Take(6).ToList();
        return p;
    }

    private static double PctBooleano(List<string> naoVazios)
    {
        var valores = naoVazios.Select(v => v.ToLowerInvariant().Trim()).Where(v => v.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (valores.Count == 0)
            return 0;
        return ParesBooleanos.Any(par => valores.All(par.Contains)) ? 1.0 : 0.0;
    }

    // ------------------------------------------------------------------ identificadores

    private static bool CpfValido(string d)
    {
        if (d.Length != 11 || d.All(c => c == d[0]))
            return false;
        var soma = 0;
        for (var i = 0; i < 9; i++)
            soma += (d[i] - '0') * (10 - i);
        var resto = soma * 10 % 11;
        if ((resto >= 10 ? 0 : resto) != d[9] - '0')
            return false;
        soma = 0;
        for (var i = 0; i < 10; i++)
            soma += (d[i] - '0') * (11 - i);
        resto = soma * 10 % 11;
        return (resto >= 10 ? 0 : resto) == d[10] - '0';
    }

    private static readonly int[] PesosCnpj1 = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
    private static readonly int[] PesosCnpj2 = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];

    private static bool CnpjValido(string d)
    {
        if (d.Length != 14 || d.All(c => c == d[0]))
            return false;
        var soma = 0;
        for (var i = 0; i < 12; i++)
            soma += (d[i] - '0') * PesosCnpj1[i];
        var resto = soma % 11;
        if ((resto < 2 ? 0 : 11 - resto) != d[12] - '0')
            return false;
        soma = 0;
        for (var i = 0; i < 13; i++)
            soma += (d[i] - '0') * PesosCnpj2[i];
        resto = soma % 11;
        return (resto < 2 ? 0 : 11 - resto) == d[13] - '0';
    }

    private static bool EanValido(string d)
    {
        if (d.Length is not (8 or 12 or 13 or 14))
            return false;
        var soma = 0;
        for (var i = 0; i < d.Length - 1; i++)
        {
            var digito = d[d.Length - 2 - i] - '0';
            soma += digito * (i % 2 == 0 ? 3 : 1);
        }
        return (10 - soma % 10) % 10 == d[^1] - '0';
    }

    /// <summary>CPF/CNPJ/EAN por comprimento ~100% consistente + dígito verificador numa amostra.</summary>
    public static (string? Tipo, double Taxa) DetectarIdentificador(IReadOnlyList<string> naoVazios)
    {
        if (naoVazios.Count == 0)
            return (null, 0);
        var digitos = naoVazios.Select(Texto.SoDigitos).ToList();
        var n = (double)digitos.Count;

        foreach (var (tamanho, nome, validador) in new (int, string, Func<string, bool>)[]
                        { (11, "CPF", CpfValido), (14, "CNPJ", CnpjValido) })
        {
            var noTamanho = digitos.Where(d => d.Length == tamanho).ToList();
            if (noTamanho.Count / n < LimiarComprimentoConsistente)
                continue;
            var amostra = noTamanho.Take(MaxAmostraChecksum).ToList();
            var taxa = (double)amostra.Count(validador) / amostra.Count;
            if (taxa >= LimiarChecksumCpfCnpj)
                return (nome, taxa);
        }

        foreach (var tamanho in new[] { 8, 12, 13, 14 })
        {
            var noTamanho = digitos.Where(d => d.Length == tamanho).ToList();
            if (noTamanho.Count / n < LimiarComprimentoConsistente)
                continue;
            var amostra = noTamanho.Take(MaxAmostraChecksum).ToList();
            var taxa = (double)amostra.Count(EanValido) / amostra.Count;
            if (taxa >= LimiarChecksumEan)
                return ("EAN", taxa);
        }
        return (null, 0);
    }

    private static bool NomeSugereBooleano(string? nome) =>
        !string.IsNullOrEmpty(nome) && PrefixosBooleanos.Any(nome.ToLowerInvariant().Contains);

    private static bool NomeSugereCodigo(string? nome) => !string.IsNullOrEmpty(nome) && PrefixoCodigo().IsMatch(nome);

    /// <summary>
    /// Coluna 100% inteira que mesmo assim parece identificador: zero à esquerda + largura variável (sem o
    /// sinal) + alta cardinalidade; ou largura fixa + zero à esquerda + nome de código (último recurso).
    /// </summary>
    public static string? PareceIdentificador(PerfilColuna perfil, IReadOnlyList<string> naoVazios, string? nome)
    {
        if (perfil.NaoVazios == 0)
            return null;
        var cardinalidade = (double)perfil.Distintos / perfil.NaoVazios;
        var nucleos = naoVazios.Select(v => ParserPtBr.Nucleo(v).Nucleo ?? "").ToList();
        var larguras = nucleos.Select(Texto.Tamanho).ToList();
        var larguraFixa = larguras.Min() == larguras.Max();
        if (!nucleos.Any(c => ZeroAEsquerda().IsMatch(c)))
            return null;
        if (!larguraFixa && cardinalidade > LimiarCardinalidadeIdentificador)
            return "largura variável (sinal à parte) + zero à esquerda + alta cardinalidade: parece identificador, não quantidade";
        if (NomeSugereCodigo(nome))
            return "largura fixa + zero à esquerda + nome sugere código/identificador (desempate por nome, último recurso)";
        return null;
    }

    // ------------------------------------------------------------------ numérico

    public static DecisaoTipo TipoNumerico(IEnumerable<string?> normalizados)
    {
        var validos = normalizados.Where(v => v is not null).Select(v => v!).ToList();
        if (validos.Count == 0)
            return new DecisaoTipo { Tipo = TipoAlvo.TEXT, Confianca = 0, Motivo = "sem valores numéricos válidos" };

        if (!validos.Any(v => v.Contains('.')))
        {
            long? minimo = null, maximo = null;
            var estouro = false;
            foreach (var v in validos)
            {
                if (!long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x))
                {
                    estouro = true;
                    continue;
                }
                minimo = minimo is null ? x : Math.Min(minimo.Value, x);
                maximo = maximo is null ? x : Math.Max(maximo.Value, x);
            }
            if (estouro)
            {
                var precisao = validos.Max(v => Texto.Tamanho(RemoverPrimeiro(v, '-')));
                return new DecisaoTipo { Tipo = TipoAlvo.NUMERIC, Precisao = precisao, Escala = 0, Confianca = 0.8,
                    Motivo = "inteiro maior que o limite de BIGINT" };
            }
            // Sem SMALLINT: o tipo trava com o primeiro arquivo da tabela e um código que ia até 32.767 passa
            // disso no arquivo seguinte (achado real: `pdv` da t_bees_force virou NULL acima de 32.767).
            var alvo = minimo >= int.MinValue && maximo <= int.MaxValue ? TipoAlvo.INTEGER : TipoAlvo.BIGINT;
            return new DecisaoTipo { Tipo = alvo, Confianca = 0.9, Motivo = "valores inteiros" };
        }

        // A escala da coluna é a MAIOR quantidade de casas vista; a precisão tem de caber os dígitos inteiros da
        // linha mais larga MAIS essa escala ("13134.532" numa coluna de escala 4 precisa de 9 dígitos).
        var maxEscala = 0;
        var maxInteiros = 0;
        foreach (var v in validos)
        {
            var m = CasasDecimais().Match(v);
            var escala = m.Success ? Texto.Tamanho(m.Groups[1].Value) : 0;
            var total = Texto.Tamanho(v.Replace(".", "").Replace("-", ""));
            maxEscala = Math.Max(maxEscala, escala);
            maxInteiros = Math.Max(maxInteiros, total - escala);
        }
        return new DecisaoTipo { Tipo = TipoAlvo.NUMERIC, Precisao = maxInteiros + maxEscala, Escala = maxEscala,
            Confianca = 0.9, Motivo = "valores decimais" };
    }

    private static string RemoverPrimeiro(string s, char c)
    {
        var i = s.IndexOf(c);
        return i < 0 ? s : s.Remove(i, 1);
    }

    // ------------------------------------------------------------------ árvore principal

    /// <param name="naoVazios">Valores com conteúdo, já sem espaços nas pontas.</param>
    /// <param name="formasNaoVazias">Forma de cada valor de <paramref name="naoVazios"/>.</param>
    /// <param name="normalizadosNaoVazios">String decimal de cada valor, pela convenção da coluna.</param>
    public static DecisaoTipo InferirTipo(PerfilColuna perfil, IReadOnlyList<string> naoVazios, string? nome,
        IReadOnlyList<Forma> formasNaoVazias, IReadOnlyList<string?> normalizadosNaoVazios, Limiares? limiares = null)
    {
        limiares ??= Limiares.Padrao;
        if (perfil.NaoVazios == 0)
            return new DecisaoTipo { Tipo = TipoAlvo.TEXT, Confianca = 0, Motivo = "coluna vazia" };

        // CPF/CNPJ/EAN nunca têm letra: coluna com letra nem passa pelo checksum.
        var (tipoId, taxa) = perfil.TemLetra ? (null, 0) : DetectarIdentificador(naoVazios);
        if (tipoId is not null)
        {
            var tamanho = tipoId switch { "CPF" => 11, "CNPJ" => 14, _ => perfil.MaiorTamanho };
            return new DecisaoTipo
            {
                Tipo = TipoAlvo.VARCHAR, VarcharLen = tamanho, Identificador = true, TipoIdentificador = tipoId,
                Confianca = taxa,
                Motivo = $"formato {tipoId} — {taxa:P0} dos valores de {tamanho} dígitos passam no dígito verificador",
            };
        }

        if (perfil.PctBooleano >= 0.999)
            return new DecisaoTipo { Tipo = TipoAlvo.BOOLEAN, Confianca = 0.9,
                Motivo = "conjunto de valores é vocabulário booleano conhecido (S/N, SIM/NAO, ...)" };
        if (perfil.Distintos == 2 && perfil.Amostra.Count > 0
            && perfil.Amostra.Select(v => v.Trim()).All(v => v is "0" or "1") && NomeSugereBooleano(nome))
            return new DecisaoTipo { Tipo = TipoAlvo.BOOLEAN, Confianca = 0.6,
                Motivo = "valores 0/1 + nome da coluna sugere flag booleana (desempate por nome)" };

        if (perfil.PctNumerico >= limiares.ConversaoMinima)
        {
            var convencao = ParserPtBr.ConvencaoDaColuna(formasNaoVazias, limiares);
            if (convencao == Convencao.CONFLICT)
                return new DecisaoTipo { Tipo = TipoAlvo.TEXT, Confianca = 0.3, Convencao = convencao,
                    Motivo = "convenção numérica conflitante (evidência BR e ISO na mesma coluna)" };
            if (convencao == Convencao.UNKNOWN)
                return new DecisaoTipo { Tipo = TipoAlvo.TEXT, Confianca = 0.3, Convencao = convencao,
                    Motivo = "convenção numérica ambígua, sem resolução automática configurada" };

            var decisao = TipoNumerico(normalizadosNaoVazios);
            decisao.Convencao = convencao;
            if (Tipos.EhInteiro(decisao.Tipo) && PareceIdentificador(perfil, naoVazios, nome) is { } motivo)
                return new DecisaoTipo { Tipo = TipoAlvo.TEXT, Identificador = true, Confianca = 0.6,
                    Convencao = convencao, Motivo = motivo };
            return decisao;
        }

        if (Datas.PctData(naoVazios) >= limiares.ConversaoMinima)
            return new DecisaoTipo
            {
                Tipo = Datas.TodasMeiaNoite(naoVazios) ? TipoAlvo.DATE : TipoAlvo.TIMESTAMP, Confianca = 0.85,
                Motivo = "valores batem padrão de data reconhecido",
            };

        return perfil.MaiorTamanho <= 255
            ? new DecisaoTipo { Tipo = TipoAlvo.VARCHAR, VarcharLen = 255, Confianca = 0.5, Motivo = "texto curto" }
            : new DecisaoTipo { Tipo = TipoAlvo.TEXT, Confianca = 0.5, Motivo = "texto longo" };
    }

    // ------------------------------------------------------------------ conciliação entre arquivos

    // Dígitos para caber o maior valor de cada inteiro do Postgres (dimensiona o NUMERIC conciliado).
    private static int DigitosMaximos(TipoAlvo t) => t switch
    {
        TipoAlvo.SMALLINT => 5,
        TipoAlvo.INTEGER => 10,
        _ => 19,
    };

    /// <summary>
    /// Concilia o padrão global da coluna (de outros arquivos) com o tipo deste arquivo: só anda para o tipo
    /// mais amplo; TEXT nunca volta a ser numérico.
    /// </summary>
    public static DecisaoTipo Combinar(DecisaoTipo? anterior, DecisaoTipo nova)
    {
        if (anterior is null)
            return nova;
        var confianca = Math.Max(anterior.Confianca, nova.Confianca);

        if (anterior.Tipo == nova.Tipo)
        {
            if (nova.Tipo == TipoAlvo.NUMERIC)
            {
                // Preserva o maior número de dígitos INTEIROS dos dois lados (não maxar precisão e escala
                // separadamente: NUMERIC(8,2) com NUMERIC(6,4) daria NUMERIC(8,4), que não cabe o primeiro).
                var escala = Math.Max(anterior.Escala ?? 0, nova.Escala ?? 0);
                var inteiros = Math.Max(Math.Max((anterior.Precisao ?? 0) - (anterior.Escala ?? 0),
                    (nova.Precisao ?? 0) - (nova.Escala ?? 0)), 0);
                return new DecisaoTipo { Tipo = TipoAlvo.NUMERIC, Escala = escala, Precisao = inteiros + escala,
                    Confianca = confianca,
                    Motivo = "conciliado (mesmo tipo, dígitos inteiros e escala máximos preservados)" };
            }
            if (nova.Tipo == TipoAlvo.VARCHAR)
                return new DecisaoTipo
                {
                    Tipo = TipoAlvo.VARCHAR, VarcharLen = Math.Max(anterior.VarcharLen ?? 0, nova.VarcharLen ?? 0),
                    Identificador = anterior.Identificador || nova.Identificador,
                    TipoIdentificador = anterior.TipoIdentificador ?? nova.TipoIdentificador,
                    Confianca = confianca, Motivo = "conciliado (mesmo tipo, largura máxima)",
                };
            return nova;
        }

        var tipos = new HashSet<TipoAlvo> { anterior.Tipo, nova.Tipo };
        if (tipos.Contains(TipoAlvo.TEXT))
            return new DecisaoTipo { Tipo = TipoAlvo.TEXT, Confianca = confianca,
                Motivo = "TEXT não regride para outro tipo (uma vez texto, sempre texto)" };

        if (Tipos.EhInteiro(anterior.Tipo) && Tipos.EhInteiro(nova.Tipo))
        {
            var vencedor = Tipos.OrdemInteiro(anterior.Tipo) >= Tipos.OrdemInteiro(nova.Tipo) ? anterior.Tipo : nova.Tipo;
            return new DecisaoTipo { Tipo = vencedor, Confianca = confianca,
                Motivo = $"conciliado entre tipos inteiros (vence o mais amplo: {vencedor})" };
        }

        if (tipos.Contains(TipoAlvo.NUMERIC) && tipos.Any(Tipos.EhInteiro))
        {
            var numerico = anterior.Tipo == TipoAlvo.NUMERIC ? anterior : nova;
            var inteiro = anterior.Tipo == TipoAlvo.NUMERIC ? nova : anterior;
            var escala = numerico.Escala ?? 0;
            // O lado NUMERIC só viu o próprio arquivo: a precisão final tem de caber toda a faixa do inteiro já
            // gravado (achado real: numeric field overflow no ALTER).
            var precisao = Math.Max(numerico.Precisao ?? 0, DigitosMaximos(inteiro.Tipo) + escala);
            return new DecisaoTipo { Tipo = TipoAlvo.NUMERIC, Escala = escala, Precisao = precisao, Confianca = confianca,
                Motivo = "inteiro conciliado com NUMERIC (NUMERIC é mais amplo; precisão ampliada para caber toda a faixa do tipo inteiro)" };
        }

        if (tipos.SetEquals([TipoAlvo.DATE, TipoAlvo.TIMESTAMP]))
            return new DecisaoTipo { Tipo = TipoAlvo.TIMESTAMP, Confianca = confianca,
                Motivo = "DATE conciliado com TIMESTAMP (TIMESTAMP é mais amplo)" };

        return new DecisaoTipo { Tipo = TipoAlvo.TEXT, Confianca = 0.3,
            Motivo = $"combinação incompatível ({anterior.Tipo} x {nova.Tipo}) -> TEXT" };
    }
}
