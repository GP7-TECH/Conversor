using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ConversorServidor.Motor;
using ExcelDataReader;

namespace ConversorServidor.Testes;

public class ServidorTestes
{
    private static JsonElement Descompactar(byte[] gz)
    {
        using var entrada = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
        using var saida = new MemoryStream();
        entrada.CopyTo(saida);
        return JsonDocument.Parse(saida.ToArray()).RootElement.Clone();
    }

    [Fact]
    public void Corpo_da_gravacao_leva_colunas_copia_e_anomalias()
    {
        var csv = "cod;valor;nome;dia\n1;10,50;Bar A;01/12/2026\n2;abc;Bar\\B;02/12/2026\n3;7;C;03/12/2026\n";
        var r = Pipeline.ProcessarArquivo("a.csv", Encoding.UTF8.GetBytes(csv),
            fixos: new Dictionary<string, DecisaoTipo> { ["valor"] = new() { Tipo = TipoAlvo.NUMERIC, Precisao = 10, Escala = 2 } });
        var corpo = Descompactar(Gravador.CorpoGravacao("a.csv", "vendas", r, 1.234));

        Assert.Equal("a.csv", corpo.GetProperty("nome_arquivo").GetString());
        Assert.Equal("vendas", corpo.GetProperty("pasta").GetString());
        Assert.Equal(3, corpo.GetProperty("linhas").GetInt32());
        Assert.Equal(1.23, corpo.GetProperty("tempo_segundos").GetDouble());
        var colunas = corpo.GetProperty("colunas").EnumerateArray().ToList();
        Assert.Equal(["cod", "valor", "nome", "dia"], colunas.Select(c => c.GetProperty("nome").GetString()));
        Assert.Equal("NUMERIC", colunas[1].GetProperty("tipo").GetString());
        Assert.Equal(10, colunas[1].GetProperty("precisao").GetInt32());

        var linhas = corpo.GetProperty("dados").GetString()!.Split('\n');
        Assert.Equal(4, linhas.Length);   // 3 linhas + o vazio depois do último \n
        Assert.Equal("", linhas[3]);
        Assert.Equal("1\t10.50\tBar A\t2026-12-01", linhas[0]);
        Assert.Equal("2\t\\N\tBar\\\\B\t2026-12-02", linhas[1]);   // valor inválido vira NULL; barra escapada

        var anomalia = Assert.Single(corpo.GetProperty("anomalias").EnumerateArray());
        Assert.Equal(3, anomalia.GetProperty("linha").GetInt32());   // linha 2 dos dados = linha 3 do arquivo
        Assert.Equal("valor", anomalia.GetProperty("coluna").GetString());
        Assert.Equal("abc", anomalia.GetProperty("valor").GetString());
    }

    [Fact]
    public void Coluna_travada_como_cpf_alarga_quando_o_arquivo_traz_cnpj()
    {
        // t_digitais_cupons.documento estava VARCHAR(11) (CPF) e o arquivo de 19/12 trouxe CNPJ: o banco recusava tudo.
        var csv = "documento;valor\n529.982.247-25;1\n11.222.333/0001-81;2\n";
        var fixo = new DecisaoTipo { Tipo = TipoAlvo.VARCHAR, VarcharLen = 11, Identificador = true, TipoIdentificador = "CPF" };
        var r = Pipeline.ProcessarArquivo("c.csv", Encoding.UTF8.GetBytes(csv),
            fixos: new Dictionary<string, DecisaoTipo> { ["documento"] = fixo });
        var corpo = Descompactar(Gravador.CorpoGravacao("c.csv", "digitais_cupons", r, 0));

        var documento = corpo.GetProperty("colunas").EnumerateArray().First();
        Assert.Equal("VARCHAR", documento.GetProperty("tipo").GetString());
        Assert.Equal(14, documento.GetProperty("varchar_len").GetInt32());   // os dígitos do CNPJ, sem a pontuação
        Assert.Empty(corpo.GetProperty("anomalias").EnumerateArray());
        Assert.Equal(["52998224725\t1", "11222333000181\t2", ""], corpo.GetProperty("dados").GetString()!.Split('\n'));
        Assert.Equal(11, fixo.VarcharLen);   // o travado recebido não é alterado: a cópia é que cresce
    }

    [Fact]
    public void Identificador_travado_que_ja_cabe_fica_com_a_largura_da_tabela()
    {
        var csv = "documento;n\n529.982.247-25;1\n";
        var r = Pipeline.ProcessarArquivo("c.csv", Encoding.UTF8.GetBytes(csv), fixos: new Dictionary<string, DecisaoTipo>
            { ["documento"] = new() { Tipo = TipoAlvo.VARCHAR, VarcharLen = 14, Identificador = true, TipoIdentificador = "CNPJ" } });
        Assert.Equal(14, r.Colunas[0].Decisao.VarcharLen);
    }

    [Fact]
    public void Texto_comum_travado_continua_sem_alargar()
    {
        // Regra do motor de sempre (corpus fixo.csv): valor maior que a coluna vira anomalia, a largura não muda.
        var csv = "nome;n\nBar;1\nMercearia do Bairro;2\n";
        var r = Pipeline.ProcessarArquivo("t.csv", Encoding.UTF8.GetBytes(csv),
            fixos: new Dictionary<string, DecisaoTipo> { ["nome"] = new() { Tipo = TipoAlvo.VARCHAR, VarcharLen = 5 } });
        Assert.Equal(5, r.Colunas[0].Decisao.VarcharLen);
        Assert.Contains(r.Anomalias, a => a.Coluna == "nome");
    }

    [Theory]
    [InlineData(null, "\\N")]
    [InlineData(true, "t")]
    [InlineData(false, "f")]
    [InlineData(42L, "42")]
    [InlineData("a\tb\nc\rd\\e\0f", "a\\tb\\nc\\rd\\\\ef")]
    public void Valor_em_formato_copy(object? valor, string esperado) => Assert.Equal(esperado, Gravador.ValorCopia(valor));

    [Fact]
    public void Data_em_formato_copy()
    {
        Assert.Equal("2026-12-01", Gravador.ValorCopia(new ValorData(new DateTime(2026, 12, 1), true)));
        Assert.Equal("2026-12-01 08:05:09.000000", Gravador.ValorCopia(new ValorData(new DateTime(2026, 12, 1, 8, 5, 9), false)));
    }

    [Fact]
    public void Modelo_xlsx_e_lido_pelo_excel()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var colunas = new[] { "cod_cliente", "razão social", "valor & total", "<data>" };
        var bytes = XlsxSimples.Cabecalho(colunas);
        using var leitor = ExcelReaderFactory.CreateReader(new MemoryStream(bytes));
        Assert.True(leitor.Read());
        Assert.Equal(colunas, Enumerable.Range(0, leitor.FieldCount).Select(i => leitor.GetValue(i)?.ToString()).ToArray());
        Assert.False(leitor.Read());
    }

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void Letra_da_coluna(int indice, string letra) => Assert.Equal(letra, XlsxSimples.Coluna(indice));

    [Fact]
    public void Leia_me_lista_todas_as_pastas()
    {
        var texto = ModeloPastas.LeiaMeGeral();
        foreach (var p in ModeloPastas.Pastas)
            Assert.Contains(p.Tabela, texto);
    }

    [Fact]
    public void Zip_do_modelo_tira_as_colunas_automaticas()
    {
        var tabela = ModeloPastas.Pastas[0];
        var zip = ModeloPastas.GerarZip(new Dictionary<string, List<(string Coluna, string Tipo)>>
        {
            [tabela.Tabela] = [("pdv", "integer"), ("arquivo_origem", "text"), ("nome", "character varying")],
        });
        using var arquivo = new ZipArchive(new MemoryStream(zip));
        var modelo = arquivo.Entries.Single(e => e.FullName.StartsWith($"{tabela.Nome}/.MODELO"));
        Assert.Equal(ModeloPastas.Pastas.Length + 2, arquivo.Entries.Count);   // LEIA-ME geral + um por pasta + 1 modelo
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var s = new MemoryStream();
        modelo.Open().CopyTo(s);
        s.Position = 0;
        if (tabela.Formato == "csv")
            Assert.Equal("pdv;nome", Encoding.UTF8.GetString(s.ToArray()).Trim('﻿', '\r', '\n'));
        else
        {
            using var leitor = ExcelReaderFactory.CreateReader(s);
            Assert.True(leitor.Read());
            Assert.Equal(["pdv", "nome"], Enumerable.Range(0, leitor.FieldCount).Select(i => leitor.GetValue(i)?.ToString()));
        }
    }
}
