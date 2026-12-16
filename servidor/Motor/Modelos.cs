namespace ConversorServidor.Motor;

// Contrato de dados do motor de tipagem (port do antigo pacote Python livefolder). Os nomes dos enums são
// os mesmos textos gravados no banco (tb_metadados_colunas.tipo_banco), então não renomeie.

/// <summary>Forma de um valor numérico textual, antes de decidir o significado dele.</summary>
public enum Forma
{
    EMPTY,
    INTEGER_PLAIN,
    DECIMAL_COMMA,
    MULTI_DOT_GROUPED,
    SINGLE_DOT_OTHER_DIGITS,
    SINGLE_DOT_3DIGITS,
    NOT_NUMERIC_SHAPED,
    MALFORMED,
}

/// <summary>Convenção numérica resolvida para uma coluna inteira.</summary>
public enum Convencao
{
    BR,
    ISO,
    UNKNOWN,
    CONFLICT,
}

/// <summary>Tipo lógico final, 1:1 com um tipo de coluna do Postgres.</summary>
public enum TipoAlvo
{
    BOOLEAN,
    SMALLINT,
    INTEGER,
    BIGINT,
    NUMERIC,
    DATE,
    TIMESTAMP,
    VARCHAR,
    TEXT,
}

public enum Veredito
{
    STRICT_OK,
    ACCEPT,
    WARN,
    BLOCK,
}

public static class Tipos
{
    /// <summary>Ordem de abrangência entre os inteiros. NUMERIC fica fora: todo inteiro cabe nele, a volta não.</summary>
    public static int? OrdemInteiro(TipoAlvo t) => t switch
    {
        TipoAlvo.SMALLINT => 0,
        TipoAlvo.INTEGER => 1,
        TipoAlvo.BIGINT => 2,
        _ => null,
    };

    public static bool EhInteiro(TipoAlvo t) => OrdemInteiro(t) is not null;
}

/// <summary>Resultado da árvore de decisão de tipo de uma coluna.</summary>
public sealed class DecisaoTipo
{
    public TipoAlvo Tipo { get; set; }
    public int? Escala { get; set; }
    public int? Precisao { get; set; }
    public int? VarcharLen { get; set; }
    public bool Identificador { get; set; }
    /// <summary>"CPF", "CNPJ", "EAN" ou null.</summary>
    public string? TipoIdentificador { get; set; }
    public double Confianca { get; set; }
    public string Motivo { get; set; } = "";
    public Convencao Convencao { get; set; } = Convencao.UNKNOWN;

    public DecisaoTipo Copia() => (DecisaoTipo)MemberwiseClone();
}

/// <summary>Perfil estatístico de uma coluna.</summary>
public sealed class PerfilColuna
{
    public string Nome = "";
    public int Total;
    public int Nulos;
    public int Brancos;
    public int Distintos;
    public int MenorTamanho;
    public int MaiorTamanho;
    public double PctNumerico;
    public double PctInteiro;
    public double PctDecimal;
    public double PctBooleano;
    public bool TemLetra;
    public bool TemZeroAEsquerda;
    public List<string> Amostra = [];

    public int NaoVazios => Total - Nulos - Brancos;
}

/// <summary>Um valor que não coube no tipo decidido da coluna (vira NULL na carga e é registrado).</summary>
public sealed class Anomalia(int linha, string coluna, string valor, string motivo)
{
    public int Linha { get; set; } = linha;
    public string Coluna { get; } = coluna;
    public string Valor { get; } = valor;
    public string Motivo { get; } = motivo;
}

/// <summary>Limiares de aceitação de sujeira.</summary>
public sealed class Limiares
{
    /// <summary>Fração mínima dos valores não vazios que precisa bater com o tipo candidato.</summary>
    public double ConversaoMinima { get; init; } = 0.95;
    public double Aceita { get; init; } = 0.001;
    public double Alerta { get; init; } = 0.01;
    public bool ResolverDesconhecidaComoBr { get; init; } = true;

    public static Limiares Padrao { get; } = new();
}
