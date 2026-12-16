using System.IO.Compression;
using System.Security;
using System.Text;

namespace ConversorServidor;

/// <summary>
/// Gera um .xlsx de uma planilha só com a linha de cabeçalho (negrito, branco sobre azul, congelada). É tudo
/// o que o modelo de pastas precisa, sem depender de biblioteca de Excel.
/// </summary>
public static class XlsxSimples
{
    public static byte[] Cabecalho(IReadOnlyList<string> colunas, string nomePlanilha = "dados")
    {
        using var memoria = new MemoryStream();
        using (var zip = new ZipArchive(memoria, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Parte(string caminho, string xml)
            {
                using var s = zip.CreateEntry(caminho, CompressionLevel.Optimal).Open();
                var bytes = new UTF8Encoding(false).GetBytes(xml);
                s.Write(bytes);
            }

            Parte("[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>
                """);
            Parte("_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>
                """);
            Parte("xl/workbook.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="{SecurityElement.Escape(nomePlanilha)}" sheetId="1" r:id="rId1"/></sheets></workbook>
                """);
            Parte("xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>
                """);
            Parte("xl/styles.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF1F4E78"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
                """);

            var cols = new StringBuilder();
            var celulas = new StringBuilder();
            for (var i = 0; i < colunas.Count; i++)
            {
                var largura = Math.Max(12, colunas[i].Length + 4);
                cols.Append($"""<col min="{i + 1}" max="{i + 1}" width="{largura}" customWidth="1"/>""");
                celulas.Append($"""<c r="{Coluna(i)}1" t="inlineStr" s="1"><is><t xml:space="preserve">{SecurityElement.Escape(colunas[i])}</t></is></c>""");
            }
            Parte("xl/worksheets/sheet1.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>{(colunas.Count > 0 ? $"<cols>{cols}</cols>" : "")}<sheetData><row r="1">{celulas}</row></sheetData></worksheet>
                """);
        }
        return memoria.ToArray();
    }

    /// <summary>Letra da coluna: 0 = A, 25 = Z, 26 = AA.</summary>
    public static string Coluna(int indice)
    {
        var s = "";
        for (var n = indice + 1; n > 0; n = (n - 1) / 26)
            s = (char)('A' + (n - 1) % 26) + s;
        return s;
    }
}
