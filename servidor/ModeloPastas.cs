using System.IO.Compression;
using System.Text;

namespace ConversorServidor;

/// <summary>
/// Modelo de pastas do conversor: um .zip com uma pasta por tabela lida pelo GP7, cada uma com LEIA-ME.txt e um
/// modelo do arquivo esperado. O app baixa (GET /modelo-pastas) e extrai na pasta que vai monitorar. Os modelos
/// começam com "." para o app não enviá-los. As colunas vêm da API Central na hora (GET /empresas/{id}/conversor/colunas).
/// </summary>
public static class ModeloPastas
{
    // Colunas que o próprio conversor acrescenta (e lixo de CSV com linha "sep=;"): não vão no modelo.
    private static readonly HashSet<string> Automaticas = ["arquivo_origem", "unb_arquivo", "arquivo_atualizado_em", "sep", "coluna_sem_nome_1"];

    private static readonly Dictionary<string, string> NomesTipos = new()
    {
        ["integer"] = "número inteiro", ["smallint"] = "número inteiro", ["bigint"] = "número inteiro",
        ["numeric"] = "número decimal", ["double precision"] = "número decimal", ["real"] = "número decimal",
        ["date"] = "data (dd/mm/aaaa)", ["timestamp without time zone"] = "data e hora", ["boolean"] = "sim/não",
        ["text"] = "texto", ["character varying"] = "texto",
    };

    public sealed record Pasta(string Nome, string Tabela, string Formato, string[] Arquivos, string Origem, string Usado,
        string? Nomes = null, string? Atencao = null);

    public static readonly Pasta[] Pastas =
    [
        new("Bees_Force", "t_bees_force", "xlsx", ["2026-12_817260.xlsx", "2026-12_835242.xlsx", "2026-12_1027263.xlsx"],
            "Exportação de tarefas do BEES Force, um arquivo por operação e por mês.",
            "Remuneração (pontos Force validados), Tarefas, Loja Ideal, Score5 e catálogo de metas do Painel.",
            "AAAA-MM_<UNB>.xlsx (ex.: 2026-12_817260.xlsx). Reenviar o mesmo nome substitui aquele mês daquela "
            + "operação; mês novo = arquivo novo, e o histórico dos meses anteriores fica.",
            "O Excel corta a exportação em 150.000 linhas: se chegar perto disso, divida o mês "
            + "(ex.: 2026-12a_817260.xlsx e 2026-12b_817260.xlsx)."),
        new("cesta_pdt", "t_cesta_pdt", "xlsx", ["base.xlsx"],
            "Cadastro de produtos: código, categoria, família, marca, retornável e segmento.",
            "Volume (painel e dia a dia), Coberturas, Crítica, Multipack, SKU por PDV, Loja Ideal."),
        new("cestas_produos", "t_cestas_produos", "xlsx", ["base.xlsx"],
            "Produtos por cesta (código abreviado, embalagem consolidada, cesta).",
            "Tarefas (produtos de cada tarefa)."),
        new("Cliente preço", "t_cliente_preço", "csv", ["Relatorio_Localizacoes.csv"],
            "Relatório de localizações/segmento de preço dos clientes (CSV separado por ponto e vírgula).",
            "Bot Cora (tabela de preços por cliente)."),
        new("D&D dezembro", "t_d_d_dezembro", "xlsx", ["817260.xlsx", "835242.xlsx", "1027263.xlsx"],
            "Histórico de volume dia a dia de dezembro (HL) dos anos anteriores: coluna 'ano' com o dia "
            + "do mês (1 a 31) e uma coluna por ano.",
            "Volume dia a dia (comparativo com dezembro dos anos anteriores).",
            "<UNB>.xlsx — o nome TEM de começar com o código da operação: é dele que sai a UNB."),
        new("idade", "t_idade", "xlsx", ["817260.xlsx", "835242.xlsx", "1027263.xlsx"],
            "Estoque por validade (local, rua, produto, quantidade, vencimento), um arquivo por operação.",
            "Grade de estoque e Crítica (idade do produto).",
            "<UNB>.xlsx — o nome TEM de começar com o código da operação. Use sempre .xlsx: "
            + "817260.csv e 817260.xlsx são nomes diferentes e as duas cargas somariam."),
        new("INFO PDV", "t_info_pdv", "xlsx", ["BASE PDVS.xlsx"],
            "Base de PDVs: código UNB+PDV, nome, cidade, segmentação, cadastro e próxima visita.",
            "Tarefas e Loja Ideal (dados do cliente)."),
        new("loja ideal", "t_loja_ideal", "xlsx", ["loja ideal.xlsx"],
            "Relatório do programa Loja Ideal por PDV (execução, sortimento, faturamento, pontos).",
            "Loja Ideal."),
        new("PDV CRITICO N.IDADE", "t_pdv_critico_n_idade", "xlsx", ["BASE CLIENTES CRITICOS.xlsx"],
            "PDVs críticos que não podem receber produto com idade acima do limite (unb, pdv, idade).",
            "Crítica de vendas."),
        new("planificador S5", "t_planificador_s5", "xlsx", ["planificador_S5.xlsx"],
            "Planificador do Score5 por PDV (KPIs, visitas, tasks).",
            "Score5 (planificador)."),
        new("portfolio S5", "t_portfolio_s5", "xlsx", ["portifolio_S5.xlsx"],
            "Portfólio do Score5 por PDV (metas e execução por produto/embalagem).",
            "Score5 (portfólio)."),
        new("Produtos preço", "t_produtos_preço", "csv", ["PrecosSegmentos.csv"],
            "Tabela de preços por segmento/localização/SKU (CSV separado por ponto e vírgula).",
            "Bot Cora (preços)."),
        new("Resumo Tasks", "t_resumo_tasks", "xlsx", ["data_lote_01.xlsx"],
            "Resumo das tasks: texto simplificado da task e o SKU/categoria/família/marca/embalagem dela.",
            "Tarefas (produtos por task) e catálogo de tasks.",
            "Arquivos em lotes (a exportação passa de 150.000 linhas). Cada nome é uma carga: reenviar o "
            + "mesmo nome substitui aquele lote; nome novo SOMA ao que já existe."),
    ];

    public static byte[] Csv(IReadOnlyList<string> cabecalho)
    {
        static string Campo(string v) => v.IndexOfAny([';', '"', '\r', '\n']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(string.Join(";", cabecalho.Select(Campo)) + "\r\n")).ToArray();
    }

    public static string LeiaMe(Pasta p, List<(string Coluna, string Tipo)> cols)
    {
        var l = new List<string>
        {
            $"PASTA: {p.Nome}", $"TABELA NO BANCO: public.{p.Tabela}", "", "O QUE É:", $"  {p.Origem}", "", "ONDE O SITE USA:",
            $"  {p.Usado}", "", "ARQUIVOS QUE O CONVERSOR LÊ NESTA PASTA:",
        };
        l.AddRange(p.Arquivos.Select(a => $"  - {a}"));
        if (p.Nomes is not null)
            l.AddRange(["", "REGRA DO NOME:", $"  {p.Nomes}"]);
        l.AddRange(["", "COMO SUBSTITUIR OS DADOS:",
            "  Salve o arquivo novo aqui com o MESMO nome do anterior. O conversor apaga as linhas que vieram",
            "  daquele nome e grava as novas. Um nome diferente não substitui nada: soma.",
            "  A primeira linha da planilha é o cabeçalho; dados a partir da linha 2."]);
        if (p.Atencao is not null)
            l.AddRange(["", "ATENÇÃO:", $"  {p.Atencao}"]);
        l.AddRange(["", "MODELO:",
            $"  .MODELO - {p.Arquivos[0]} tem o cabeçalho esperado. Ele começa com ponto, então o conversor",
            "  não o envia. Para usar: copie, renomeie sem o '.MODELO - ' e preencha (ou cole a exportação).", ""]);
        if (cols.Count > 0)
        {
            var largura = cols.Max(c => c.Coluna.Length);
            l.Add("COLUNAS (nome no cabeçalho -> tipo gravado no banco):");
            l.AddRange(cols.Select(c => $"  {c.Coluna.PadRight(largura)}  {NomesTipos.GetValueOrDefault(c.Tipo, c.Tipo)}"));
        }
        else
            l.Add("COLUNAS: a tabela ainda não existe no banco; o primeiro arquivo enviado define as colunas.");
        l.AddRange(["", "O conversor acrescenta sozinho: arquivo_origem (nome do arquivo), arquivo_atualizado_em",
            "(data do arquivo) e, quando o nome traz o código da operação, unb_arquivo."]);
        return string.Join("\r\n", l) + "\r\n";
    }

    public static string LeiaMeGeral()
    {
        var l = new List<string>
        {
            "ESTRUTURA DE DADOS DO CONVERSOR GP7", "", "COMO FUNCIONA",
            "  - Adicione no app Conversor a pasta onde este modelo foi extraído. Ele vigia todas as subpastas",
            "    e envia todo .xlsx, .xls, .xlsm, .xlsb e .csv novo ou alterado.",
            "  - A tabela de destino é o nome da PASTA onde o arquivo está: 'loja ideal' -> public.t_loja_ideal.",
            "    Não renomeie as pastas: nome diferente cria outra tabela, que o site não lê.",
            "  - Substituir = mesmo nome de arquivo. O conversor apaga as linhas que vieram daquele nome e grava",
            "    o conteúdo novo. Arquivo com nome novo SOMA aos dados existentes.",
            "  - Arquivos começando com '.' ou '~$' não são enviados (modelos e planilhas abertas no Excel).",
            "  - Limite de 50 MB por arquivo. Feche a planilha no Excel antes de salvar a versão final.",
            "  - Não deixe outras planilhas nas pastas: tudo que for planilha é gravado.", "", "PASTAS",
        };
        l.AddRange(Pastas.Select(p => $"  {p.Nome,-22} -> public.{p.Tabela,-24} {string.Join(", ", p.Arquivos)}"));
        l.AddRange(["", "Detalhes, colunas e regras de nome: LEIA-ME.txt de cada pasta."]);
        return string.Join("\r\n", l) + "\r\n";
    }

    /// <summary>Tabelas do modelo (para pedir as colunas à API).</summary>
    public static IEnumerable<string> Tabelas => Pastas.Select(p => p.Tabela);

    /// <summary>O zip, com as colunas de dados de cada tabela na ordem da tabela (as automáticas saem aqui).</summary>
    public static byte[] GerarZip(IReadOnlyDictionary<string, List<(string Coluna, string Tipo)>> todas)
    {
        var colunas = todas.ToDictionary(t => t.Key, t => t.Value.Where(c => !Automaticas.Contains(c.Coluna)).ToList());
        var utf8Bom = new UTF8Encoding(true);
        using var memoria = new MemoryStream();
        using (var zip = new ZipArchive(memoria, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Escrever(string caminho, byte[] bytes)
            {
                using var s = zip.CreateEntry(caminho, CompressionLevel.Optimal).Open();
                s.Write(bytes);
            }

            byte[] Texto(string s) => [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes(s)];

            Escrever("LEIA-ME.txt", Texto(LeiaMeGeral()));
            foreach (var p in Pastas)
            {
                var c = colunas.GetValueOrDefault(p.Tabela) ?? [];
                Escrever($"{p.Nome}/LEIA-ME.txt", Texto(LeiaMe(p, c)));
                if (c.Count > 0)
                {
                    var cabecalho = c.Select(x => x.Coluna).ToList();
                    Escrever($"{p.Nome}/.MODELO - {p.Arquivos[0]}", p.Formato == "csv" ? Csv(cabecalho) : XlsxSimples.Cabecalho(cabecalho));
                }
            }
        }
        return memoria.ToArray();
    }
}
