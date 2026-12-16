using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConversorServidor.Motor;

namespace ConversorServidor.Testes;

/// <summary>
/// Compara o motor C# com o motor Python antigo (livefolder) num corpus gerado por Corpus/gerar_referencia.py:
/// mesmos arquivos, mesmo resultado esperado (tipos, valores, anomalias e limpeza).
/// </summary>
public class CorpusReferenciaTestes
{
    private static readonly string Pasta = Path.Combine(AppContext.BaseDirectory, "Corpus");

    public static TheoryData<string> Casos()
    {
        var dados = new TheoryData<string>();
        var manifesto = JsonNode.Parse(File.ReadAllText(Path.Combine(Pasta, "manifest.json")))!.AsArray();
        foreach (var item in manifesto)
            dados.Add(item!["arquivo"]!.GetValue<string>());
        return dados;
    }

    private static Dictionary<string, DecisaoTipo> Decisoes(JsonNode? specs)
    {
        var saida = new Dictionary<string, DecisaoTipo>();
        foreach (var (nome, spec) in specs!.AsObject())
            saida[nome] = new DecisaoTipo
            {
                Tipo = Enum.Parse<TipoAlvo>(spec!["tipo"]!.GetValue<string>()),
                Precisao = spec["precisao"]?.GetValue<int>(),
                Escala = spec["escala"]?.GetValue<int>(),
                VarcharLen = spec["varchar_len"]?.GetValue<int>(),
                Confianca = 1,
            };
        return saida;
    }

    private static string? Render(object? v) => v switch
    {
        null => null,
        bool b => b ? "true" : "false",
        long l => l.ToString(CultureInfo.InvariantCulture),
        ValorData { SoData: true } d => d.Valor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ValorData d => d.Valor.ToString(d.Valor.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.ffffff",
            CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };

    [Theory]
    [MemberData(nameof(Casos))]
    public void Arquivo_igual_ao_motor_python(string arquivo)
    {
        var item = JsonNode.Parse(File.ReadAllText(Path.Combine(Pasta, "manifest.json")))!.AsArray()
            .First(i => i!["arquivo"]!.GetValue<string>() == arquivo)!;
        var esperado = JsonNode.Parse(File.ReadAllText(Path.Combine(Pasta, arquivo + ".esperado.json")))!;
        var bytes = File.ReadAllBytes(Path.Combine(Pasta, arquivo));

        ResultadoPipeline r;
        try
        {
            r = Pipeline.ProcessarArquivo(arquivo, bytes, Decisoes(item["padrao"]), Decisoes(item["fixos"]));
        }
        catch (FormatException e)
        {
            Assert.True(esperado["erro"] is not null, $"C# falhou e o Python não: {e.Message}");
            return;
        }
        Assert.True(esperado["erro"] is null, $"Python falhou ({esperado["erro"]}) e o C# não");

        var diferencas = new List<string>();
        var colunasEsperadas = esperado["colunas"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        var colunas = r.Colunas.Select(c => c.Nome).ToList();
        if (!colunas.SequenceEqual(colunasEsperadas))
            diferencas.Add($"colunas: esperado [{string.Join(", ", colunasEsperadas)}], veio [{string.Join(", ", colunas)}]");
        if (r.Linhas != esperado["linhas"]!.GetValue<int>())
            diferencas.Add($"linhas: esperado {esperado["linhas"]}, veio {r.Linhas}");

        var est = esperado["estrutura"]!;
        var vaziasEsperadas = est["colunas_vazias"]!.AsArray().Select(c => c!.GetValue<string>());
        if (!r.Estrutura.ColunasVazias.SequenceEqual(vaziasEsperadas))
            diferencas.Add($"colunas vazias: [{string.Join(", ", r.Estrutura.ColunasVazias)}]");
        if (r.Estrutura.LinhasLixo != est["lixo"]!.GetValue<int>())
            diferencas.Add($"linhas de lixo: esperado {est["lixo"]}, veio {r.Estrutura.LinhasLixo}");
        if (r.Estrutura.ExportacaoCortada != est["truncado"]!.GetValue<bool>())
            diferencas.Add("exportação cortada difere");
        if (r.Veredito.ToString() != esperado["veredito"]!.GetValue<string>())
            diferencas.Add($"veredito: esperado {esperado["veredito"]}, veio {r.Veredito}");

        for (var c = 0; c < r.Colunas.Count; c++)
        {
            var (nome, d) = r.Colunas[c];
            var e = esperado["decisoes"]![nome];
            if (e is null)
                continue;
            var obtido = $"{d.Tipo} p={d.Precisao} e={d.Escala} v={d.VarcharLen} id={d.Identificador}/{d.TipoIdentificador} conv={d.Convencao}";
            var queria = $"{e["tipo"]} p={e["precisao"]} e={e["escala"]} v={e["varchar_len"]} id={e["is_identificador"]!.GetValue<bool>()}/{e["tipo_identificador"]} conv={e["convencao"]}";
            if (obtido != queria)
                diferencas.Add($"[{nome}] decisão: esperado {queria}, veio {obtido}");

            var valoresEsperados = esperado["valores"]![nome]!.AsArray().Select(v => v?.GetValue<string>()).ToList();
            var valores = r.Valores[c].Select(Render).ToList();
            for (var i = 0; i < Math.Max(valores.Count, valoresEsperados.Count); i++)
            {
                var a = i < valoresEsperados.Count ? valoresEsperados[i] : "<falta>";
                var b = i < valores.Count ? valores[i] : "<falta>";
                // Diferença aceita: célula do Excel só com espaços chega vazia pelo ExcelDataReader (o calamine
                // entregava os espaços). Em coluna de texto fica NULL em vez de '' — nenhum dado se perde.
                if (a == "" && b is null && !arquivo.EndsWith(".csv"))
                    continue;
                if (a != b)
                {
                    diferencas.Add($"[{nome}] linha {i}: esperado {Mostrar(a)}, veio {Mostrar(b)}");
                    break;
                }
            }

            var anomEsperadas = (esperado["anomalias"]![nome]?.AsArray() ?? [])
                .Select(a => $"{a![0]}|{a[1]}|{a[2]}").ToList();
            var anom = r.Anomalias.Where(a => a.Coluna == nome).Select(a => $"{a.Linha}|{a.Valor}|{a.Motivo}").ToList();
            if (!anom.SequenceEqual(anomEsperadas))
                diferencas.Add($"[{nome}] anomalias: esperado {anomEsperadas.Count} ({anomEsperadas.FirstOrDefault()}), veio {anom.Count} ({anom.FirstOrDefault()})");
        }

        Assert.True(diferencas.Count == 0, $"{diferencas.Count} diferença(s):\n" + string.Join("\n", diferencas.Take(40)));
    }

    private static string Mostrar(string? s) => s is null ? "null" : JsonSerializer.Serialize(s);

    [Fact]
    public void Parser_numerico_igual_ao_motor_python()
    {
        var e = JsonNode.Parse(File.ReadAllText(Path.Combine(Pasta, "parser.esperado.json")))!;
        var valores = e["valores"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
        var analise = ParserPtBr.Analise.De(valores);
        var diferencas = new List<string>();
        var normal = new Dictionary<string, string?[]>
        {
            ["BR"] = analise.Normalizados(Convencao.BR),
            ["ISO"] = analise.Normalizados(Convencao.ISO),
            ["UNKNOWN"] = analise.Normalizados(Convencao.UNKNOWN),
        };
        for (var i = 0; i < valores.Length; i++)
        {
            var problemas = new List<string>();
            if (analise.Nucleos[i] != e["core"]![i]?.GetValue<string>())
                problemas.Add($"núcleo {Mostrar(analise.Nucleos[i])} x {e["core"]![i]}");
            if (analise.Negativos[i] != e["neg"]![i]!.GetValue<bool>())
                problemas.Add("sinal");
            if (analise.Formas[i].ToString() != e["forma"]![i]!.GetValue<string>())
                problemas.Add($"forma {analise.Formas[i]} x {e["forma"]![i]}");
            foreach (var (conv, lista) in normal)
                if (lista[i] != e[conv]![i]?.GetValue<string>())
                    problemas.Add($"{conv} {Mostrar(lista[i])} x {e[conv]![i]}");
            if (problemas.Count > 0)
                diferencas.Add($"{Mostrar(valores[i])}: {string.Join("; ", problemas)}");
        }
        foreach (var (arquivo, det) in e["deteccao"]!.AsObject())
        {
            var bytes = File.ReadAllBytes(Path.Combine(Pasta, arquivo));
            var enc = Leitores.DetectarEncoding(bytes);
            var sep = Leitores.DetectarDelimitador(Leitores.Decodificar(bytes, enc)).ToString();
            if (enc != det![0]!.GetValue<string>() || sep != det[1]!.GetValue<string>())
                diferencas.Add($"{arquivo}: detectou {enc} {Mostrar(sep)}, esperado {det[0]} {det[1]}");
        }
        Assert.True(diferencas.Count == 0, $"{diferencas.Count} diferença(s):\n" + string.Join("\n", diferencas.Take(40)));
    }
}
