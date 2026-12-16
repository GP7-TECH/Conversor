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
