using System.Globalization;
using System.Text.RegularExpressions;

namespace ConversorServidor.Motor;

/// <summary>Valor de data já convertido; <see cref="SoData"/> diz se a coluna é DATE (sem hora).</summary>
public readonly record struct ValorData(DateTime Valor, bool SoData);

/// <summary>
/// Aplica a decisão de tipo a uma coluna bruta: devolve os valores tipados (long, bool, string decimal,
/// <see cref="ValorData"/> ou texto) e as anomalias (valor que não coube vira NULL, nunca derruba a coluna).
/// </summary>
public static partial class Normalizacao
{
    private const int LimiteAnomaliasPorColuna = 500;
    private static readonly HashSet<string> Verdadeiro = ["s", "sim", "true", "verdadeiro", "y"];
    private static readonly HashSet<string> Falso = ["n", "nao", "não", "false", "falso"];

    [GeneratedRegex(@"^-?(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ParteInteira();

    public static (object?[] Valores, List<Anomalia> Anomalias) Normalizar(
        string nome, string?[] brutos, DecisaoTipo decisao, string?[] normalizados)
    {
        var n = brutos.Length;
        var limpos = new string?[n];
        var conteudo = new bool[n];
        for (var i = 0; i < n; i++)
        {
            limpos[i] = brutos[i]?.Trim();
            conteudo[i] = limpos[i] is { Length: > 0 };
        }
        var saida = new object?[n];
        var anomalias = new List<Anomalia>();
        var registradas = 0;

        // Registra no máximo LimiteAnomaliasPorColuna por motivo (o valor vira NULL de qualquer forma).
        void Falhou(int i, string motivo)
        {
            if (registradas++ < LimiteAnomaliasPorColuna)
                anomalias.Add(new Anomalia(i, nome, brutos[i] ?? "", motivo));
        }

        switch (decisao.Tipo)
        {
            case TipoAlvo.BOOLEAN:
                for (var i = 0; i < n; i++)
                {
                    var m = limpos[i]?.ToLowerInvariant();
                    saida[i] = m is null ? null : Verdadeiro.Contains(m) ? true : Falso.Contains(m) ? false : null;
                    if (conteudo[i] && saida[i] is null)
                        Falhou(i, "não reconhecido como booleano");
                }
                return (saida, anomalias);

            case TipoAlvo.SMALLINT or TipoAlvo.INTEGER or TipoAlvo.BIGINT:
                var (min, max) = decisao.Tipo switch
                {
                    TipoAlvo.SMALLINT => ((long)short.MinValue, (long)short.MaxValue),
                    TipoAlvo.INTEGER => (int.MinValue, int.MaxValue),
                    _ => (long.MinValue, long.MaxValue),
                };
                var motivoInteiro = $"não convertido para {decisao.Tipo}";
                for (var i = 0; i < n; i++)
                {
                    if (normalizados[i] is { } s
                        && long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x)
                        && x >= min && x <= max)
                        saida[i] = x;
                    else if (conteudo[i])
                        Falhou(i, motivoInteiro);
                }
                return (saida, anomalias);

            case TipoAlvo.NUMERIC:
                for (var i = 0; i < n; i++)
                {
                    saida[i] = normalizados[i];
                    if (conteudo[i] && normalizados[i] is null)
                        Falhou(i, "não convertido para NUMERIC");
                }
                // Tipo fixo da tabela: valor com mais dígitos inteiros do que a precisão comporta vira anomalia,
                // em vez de derrubar o arquivo inteiro no INSERT. Zero à esquerda não conta como dígito.
                if (decisao.Precisao is > 0)
                {
                    var maxInteiros = Math.Max(decisao.Precisao.Value - (decisao.Escala ?? 0), 0);
                    var motivo = $"fora da faixa do tipo fixo NUMERIC({decisao.Precisao},{decisao.Escala ?? 0}) da tabela";
                    var excedentes = new List<int>();
                    for (var i = 0; i < n; i++)
                    {
                        if (!conteudo[i] || saida[i] is not string v)
                            continue;
                        var m = ParteInteira().Match(v);
                        if (!m.Success)
                            continue;
                        var semZeros = m.Groups[1].Value.TrimStart('0');
                        var digitos = semZeros.Length == 0 ? 1 : Texto.Tamanho(semZeros);
                        if (digitos > maxInteiros)
                            excedentes.Add(i);
                    }
                    var contadas = 0;
                    foreach (var i in excedentes)
                    {
                        if (contadas++ < LimiteAnomaliasPorColuna)
                            anomalias.Add(new Anomalia(i, nome, brutos[i] ?? "", motivo));
                        saida[i] = null;
                    }
                }
                return (saida, anomalias);

            case TipoAlvo.VARCHAR when decisao.VarcharLen is > 0 && !decisao.Identificador:
                var motivoLargura = $"maior que a largura fixa VARCHAR({decisao.VarcharLen}) da tabela";
                for (var i = 0; i < n; i++)
                {
                    if (conteudo[i] && Texto.Tamanho(limpos[i]!) > decisao.VarcharLen)
                        Falhou(i, motivoLargura);
                    else
                        saida[i] = limpos[i];
                }
                return (saida, anomalias);

            case TipoAlvo.DATE or TipoAlvo.TIMESTAMP:
                var datas = Datas.ConverterColuna(limpos);
                var soData = decisao.Tipo == TipoAlvo.DATE;
                for (var i = 0; i < n; i++)
                {
                    if (datas[i] is { } d)
                        saida[i] = new ValorData(soData ? d.Date : d, soData);
                    else if (conteudo[i])
                        Falhou(i, "não reconhecido como data");
                }
                return (saida, anomalias);
        }

        if (decisao.Identificador)
        {
            for (var i = 0; i < n; i++)
            {
                var digitos = limpos[i] is null ? null : Texto.SoDigitos(limpos[i]!);
                saida[i] = digitos is { Length: > 0 } ? digitos : limpos[i];
            }
            return (saida, anomalias);
        }

        for (var i = 0; i < n; i++)
            saida[i] = limpos[i];
        return (saida, anomalias);
    }
}
