using System.Text;
using System.Text.RegularExpressions;

namespace ConversorServidor.Motor;

/// <summary>Planilha lida como texto: nomes das colunas e, por coluna, os valores (null = célula vazia).</summary>
public sealed class TabelaBruta
{
    public List<string> Colunas { get; } = [];
    public List<string?[]> Valores { get; } = [];
    public int Linhas => LinhaOriginal.Length;

    /// <summary>Índice (0 = primeira linha de dados lida) de cada linha, para numerar as anomalias.</summary>
    public int[] LinhaOriginal { get; set; } = [];
}

public sealed class RelatorioEstrutura
{
    public List<string> ColunasVazias { get; } = [];
    public int LinhasLixo { get; set; }
    public int LinhasVazias { get; set; }
    /// <summary>O próprio arquivo avisa que a exportação passou do limite da origem e veio incompleta.</summary>
    public bool ExportacaoCortada { get; set; }
}

/// <summary>Nomes de coluna limpos e limpeza estrutural (colunas vazias e linhas de total/rodapé).</summary>
public static partial class Estrutura
{
    // Rodapés das exportações do BEES Force e de outros painéis.
    [GeneratedRegex(@"^(TOTAL GERAL|TOTAL|SUBTOTAL|RESUMO|FILTROS APLICADOS|APPLIED FILTERS|EXPORTED DATA EXCEEDED|OS DADOS EXPORTADOS EXCEDERAM)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Lixo();

    [GeneratedRegex("^(EXPORTED DATA EXCEEDED|OS DADOS EXPORTADOS EXCEDERAM)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Cortado();

    /// <summary>Minúsculo, sem pontuação, espaços viram "_".</summary>
    public static string LimparNome(string? nome)
    {
        if (nome is null)
            return "";
        var texto = nome.Trim();
        if (texto.Equals("nan", StringComparison.OrdinalIgnoreCase))
            return "";
        texto = texto.ToLowerInvariant();
        var sb = new StringBuilder(texto.Length);
        var espaco = false;
        foreach (var r in texto.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(r))
            {
                if (!espaco)
                    sb.Append('_');
                espaco = true;
                continue;
            }
            if (Texto.EhPalavra(r))
            {
                sb.Append(r.ToString());
                espaco = false;
            }
        }
        return sb.ToString();
    }

    /// <summary>Limpa cada nome; vazio ou "unnamed" vira coluna_sem_nome_{i}; repetidos ganham _2, _3...</summary>
    public static List<string> LimparNomes(IReadOnlyList<string?> nomes)
    {
        var saida = new List<string>(nomes.Count);
        var vistos = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < nomes.Count; i++)
        {
            var nome = LimparNome(nomes[i]);
            if (nome.Length == 0 || nome.Contains("unnamed", StringComparison.Ordinal))
                nome = $"coluna_sem_nome_{i}";
            if (vistos.TryGetValue(nome, out var vezes))
            {
                vistos[nome] = vezes + 1;
                nome = $"{nome}_{vezes + 1}";
            }
            else
                vistos[nome] = 1;
            saida.Add(nome);
        }
        return saida;
    }

    private static bool Branco(string? v) => v is null || v.Trim().Length == 0;

    /// <summary>
    /// Tira colunas 100% vazias e as linhas de total/rodapé (olhando só as 3 primeiras colunas, por posição).
    /// Linhas totalmente vazias NÃO são removidas: no motor antigo a coluna interna de número de linha fazia
    /// essa checagem nunca disparar, e as tabelas existentes foram gravadas assim.
    /// </summary>
    public static RelatorioEstrutura Limpar(TabelaBruta t)
    {
        var rel = new RelatorioEstrutura();
        for (var c = t.Colunas.Count - 1; c >= 0; c--)
        {
            if (t.Valores[c].All(Branco))
            {
                rel.ColunasVazias.Insert(0, t.Colunas[c]);
                t.Colunas.RemoveAt(c);
                t.Valores.RemoveAt(c);
            }
        }
        if (t.Linhas == 0 || t.Colunas.Count == 0)
            return rel;

        var manter = new bool[t.Linhas];
        var lixo = 0;
        for (var i = 0; i < t.Linhas; i++)
        {
            var ehLixo = false;
            for (var c = 0; c < Math.Min(3, t.Colunas.Count); c++)
            {
                var texto = t.Valores[c][i]?.Trim() ?? "";
                if (Lixo().IsMatch(texto))
                    ehLixo = true;
                if (Cortado().IsMatch(texto))
                    rel.ExportacaoCortada = true;
            }
            manter[i] = !ehLixo;
            if (ehLixo)
                lixo++;
        }
        rel.LinhasLixo = lixo;
        if (lixo > 0)
        {
            for (var c = 0; c < t.Valores.Count; c++)
                t.Valores[c] = Filtrar(t.Valores[c], manter);
            t.LinhaOriginal = Filtrar(t.LinhaOriginal, manter);
        }
        return rel;
    }

    public static T[] Filtrar<T>(T[] origem, bool[] manter)
    {
        var saida = new List<T>(origem.Length);
        for (var i = 0; i < origem.Length; i++)
            if (manter[i])
                saida.Add(origem[i]);
        return saida.ToArray();
    }
}
