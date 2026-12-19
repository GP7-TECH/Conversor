namespace ConversorServidor.Motor;

public sealed class ResultadoPipeline
{
    /// <summary>Colunas na ordem do arquivo, com a decisão de tipo de cada uma.</summary>
    public List<(string Nome, DecisaoTipo Decisao)> Colunas { get; } = [];
    /// <summary>Valores tipados, por coluna (mesma ordem de <see cref="Colunas"/>).</summary>
    public List<object?[]> Valores { get; } = [];
    public List<Anomalia> Anomalias { get; } = [];
    public RelatorioEstrutura Estrutura { get; init; } = new();
    public Veredito Veredito { get; set; } = Veredito.STRICT_OK;
    public int Linhas { get; init; }
}

/// <summary>
/// Orquestra o motor sobre uma planilha lida: nomes limpos, limpeza estrutural, perfil, convenção numérica,
/// decisão de tipo (respeitando o tipo já travado da tabela), normalização e veredito de qualidade.
/// </summary>
public static class Pipeline
{
    public static ResultadoPipeline ProcessarArquivo(string nomeArquivo, byte[] conteudo,
        IReadOnlyDictionary<string, DecisaoTipo>? padrao = null, IReadOnlyDictionary<string, DecisaoTipo>? fixos = null,
        Limiares? limiares = null)
    {
        var bruta = Leitores.Ler(nomeArquivo, conteudo);
        if (bruta.Linhas == 0)
            throw new FormatException("Arquivo vazio (sem linhas).");
        return Processar(bruta, padrao, fixos, limiares);
    }

    /// <param name="padrao">Padrão GLOBAL por nome de coluna (de outras tabelas): ponto de partida de coluna nova.</param>
    /// <param name="fixos">Tipo já TRAVADO de cada coluna desta tabela: usado tal qual, sem reinferir. Só a
    /// largura de identificador cresce, quando o arquivo traz valor maior (<see cref="AlargarTexto"/>).</param>
    public static ResultadoPipeline Processar(TabelaBruta t, IReadOnlyDictionary<string, DecisaoTipo>? padrao = null,
        IReadOnlyDictionary<string, DecisaoTipo>? fixos = null, Limiares? limiares = null)
    {
        limiares ??= Limiares.Padrao;
        padrao ??= new Dictionary<string, DecisaoTipo>();
        fixos ??= new Dictionary<string, DecisaoTipo>();

        var nomes = Estrutura.LimparNomes(t.Colunas);
        t.Colunas.Clear();
        t.Colunas.AddRange(nomes);
        var estrutura = Estrutura.Limpar(t);
        // Sem nenhuma coluna com dado, não há linha a gravar (no motor antigo a tabela ficava com altura 0).
        var resultado = new ResultadoPipeline { Estrutura = estrutura, Linhas = t.Colunas.Count == 0 ? 0 : t.Linhas };

        var vereditos = new List<Veredito>();
        for (var c = 0; c < t.Colunas.Count; c++)
        {
            var nome = t.Colunas[c];
            var valores = t.Valores[c];
            var analise = ParserPtBr.Analise.De(valores);
            var perfil = Inferencia.Perfilar(nome, valores, analise.Formas);

            var naoVazios = new List<string>();
            var formas = new List<Forma>();
            var indices = new List<int>();
            for (var i = 0; i < valores.Length; i++)
            {
                if (valores[i] is { } v && v.Trim() is { Length: > 0 } limpo)
                {
                    naoVazios.Add(limpo);
                    formas.Add(analise.Formas[i]);
                    indices.Add(i);
                }
            }
            var convencao = ParserPtBr.ConvencaoDaColuna(formas, limiares);
            var normalizados = analise.Normalizados(convencao);
            var normalizadosNaoVazios = indices.Select(i => normalizados[i]).ToList();

            var doArquivo = Inferencia.InferirTipo(perfil, naoVazios, nome, formas, normalizadosNaoVazios, limiares);
            var final = fixos.TryGetValue(nome, out var fixo)
                ? fixo.Copia()
                : Inferencia.Combinar(padrao.GetValueOrDefault(nome), doArquivo);
            // A convenção (BR/ISO) é um fato DESTE arquivo: vale mesmo com o tipo travado.
            final.Convencao = doArquivo.Convencao;
            if (fixo is not null)
                AlargarTexto(final, naoVazios);

            var (tipados, anomalias) = Normalizacao.Normalizar(nome, valores, final, normalizados);
            foreach (var a in anomalias)
                if (a.Linha >= 0 && a.Linha < t.LinhaOriginal.Length)
                    a.Linha = t.LinhaOriginal[a.Linha];
            resultado.Colunas.Add((nome, final));
            resultado.Valores.Add(tipados);
            resultado.Anomalias.AddRange(anomalias);
            vereditos.Add(AvaliarColuna(naoVazios.Count, anomalias.Count, limiares));
        }
        resultado.Veredito = vereditos.Count == 0 ? Veredito.STRICT_OK : vereditos.Max();
        return resultado;
    }

    /// <summary>
    /// Identificador travado (CPF/CNPJ/EAN) cresce até o maior valor do arquivo: VARCHAR(n) vira VARCHAR(maior)
    /// e a API faz o ALTER, que não perde nada. Conta só os dígitos, que é o que vai gravado — ex.: coluna
    /// travada como CPF (11) que passa a trazer CNPJ (14). Identificador não passa pela checagem de largura da
    /// normalização, então sem isso o banco recusava o arquivo inteiro ("value too long for type character
    /// varying(11)"). Texto comum travado segue a regra de sempre: valor maior que a coluna vira anomalia.
    /// </summary>
    public static void AlargarTexto(DecisaoTipo decisao, IReadOnlyList<string> naoVazios)
    {
        if (decisao.Tipo != TipoAlvo.VARCHAR || !decisao.Identificador || decisao.VarcharLen is not > 0 || naoVazios.Count == 0)
            return;
        var maior = naoVazios.Max(v =>
        {
            var digitos = Texto.SoDigitos(v);
            return digitos.Length > 0 ? Texto.Tamanho(digitos) : Texto.Tamanho(v);
        });
        if (maior <= decisao.VarcharLen)
            return;
        decisao.Motivo = $"{decisao.Motivo} — alargada de VARCHAR({decisao.VarcharLen}) para VARCHAR({maior}): o arquivo trouxe valor maior";
        decisao.VarcharLen = maior;
    }

    public static Veredito AvaliarColuna(int total, int ruins, Limiares limiares)
    {
        if (total <= 0 || ruins <= 0)
            return Veredito.STRICT_OK;
        var taxa = (double)ruins / total;
        if (taxa <= limiares.Aceita)
            return Veredito.ACCEPT;
        return taxa <= limiares.Alerta ? Veredito.WARN : Veredito.BLOCK;
    }
}
