using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FModel.ViewModels;

namespace FModel.Services.Mcp;

/// <summary>データテーブル・カーブテーブルを、画面のテーブルビューアと同じ行と列で返す</summary>
public sealed partial class FModelMcpService
{
    public Task<object> ReadTable(string id, string path, string objectName, string filter, string[] columns, bool curveKeys, bool writeCsv, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        ValidatePage(offset, limit);
        var tables = TableDocumentBuilder.Build(LoadPackage(s, path).GetExports().Where(TableDocumentBuilder.IsTable), null, ct);
        if (tables.Count == 0) throw new NotSupportedException("The package has no data table or curve table.");

        var table = string.IsNullOrWhiteSpace(objectName)
            ? tables[0]
            : tables.Find(t => t.Name.Equals(objectName, StringComparison.OrdinalIgnoreCase)) ?? throw new KeyNotFoundException("No table with this objectName in the package.");

        var picked = Enumerable.Range(0, table.ColumnCount).ToArray();
        if (columns is { Length: > 0 })
        {
            var unknown = columns.FirstOrDefault(c => !table.Columns.Contains(c, StringComparer.OrdinalIgnoreCase));
            if (unknown is not null) throw new ArgumentException($"Unknown column '{unknown}'. Columns: {string.Join(", ", table.Columns.Take(100))}");
            // 行名は常に残す
            picked = picked.Where(i => i == 0 || columns.Contains(table.Columns[i], StringComparer.OrdinalIgnoreCase)).ToArray();
        }

        var names = picked.Select(i => table.Columns[i]).ToArray();
        var rows = table.Rows.Where(r => string.IsNullOrEmpty(filter) || r.Contains(filter)).ToArray();
        var page = Paginate(rows, offset, limit);

        string csvPath = null;
        if (writeCsv)
        {
            csvPath = McpPathPolicy.OutputFile(McpPathPolicy.NewOutputDirectory("table"), $"{table.Name}.csv");
            using var writer = new StreamWriter(csvPath, false, new UTF8Encoding(true)); // Excel が文字化けしないよう BOM を付ける
            TableDocumentBuilder.WriteCsv(writer, names, rows.Select(r => new TableRow(Cells(r))), ct);
        }

        return new
        {
            name = table.Name, type = table.TypeName, rowStruct = table.RowStructName, rowCount = table.RowCount,
            tables = tables.Count > 1 ? tables.Select(t => t.Name).ToArray() : null,
            csvPath, columns = names,
            curves = curveKeys ? page.Items.Where(r => table.Curves.ContainsKey(r.Name)).ToDictionary(r => r.Name, r => table.Curves[r.Name].Keys) : null,
            data = new McpPage<string[]>(page.Items.Select(Cells).ToArray(), page.Offset, page.Total, page.NextOffset)
        };

        string[] Cells(TableRow row) => picked.Select(i => i < row.Cells.Length ? row.Cells[i] : null).ToArray();
    }, ct);
}
