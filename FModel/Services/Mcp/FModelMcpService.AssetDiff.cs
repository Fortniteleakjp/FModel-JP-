using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Objects;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using FModel.Extensions;
using FModel.ViewModels;

namespace FModel.Services.Mcp;

/// <summary>2 つのセッションにある同じアセットの中身の差分。画面の差分表示と同じテキストを比べ、変わった箇所だけを返す。</summary>
public sealed partial class FModelMcpService
{
    private const int MaxDiffLines = 400_000;
    private const int MaxDiffLineChars = 400;

    public async Task<object> DiffAsset(string leftId, string rightId, string path, string leftPath, string objectName, int context, int offset, int limit, CancellationToken ct)
    {
        ValidatePage(offset, limit);
        if (context is < 0 or > 20) throw new ArgumentException("context must be 0..20.");
        if (string.IsNullOrWhiteSpace(leftPath)) leftPath = path;

        var left = (DiffSide) await InSession(leftId, s => ReadDiffSide(s, leftPath, objectName), ct);
        var right = (DiffSide) await InSession(rightId, s => ReadDiffSide(s, path, objectName), ct);
        if (left.Text is null && right.Text is null)
            throw new KeyNotFoundException("The asset exists in neither session. Use paths returned by fmodel_search_assets.");

        var change = left.Text is null ? "added" : right.Text is null ? "removed" : left.Text == right.Text ? "identical" : "modified";
        var (lines, inserted, deleted) = change == "modified" ? await Task.Run(() => DiffLines(left.Text, right.Text, context), ct) : ([], 0, 0);
        return new
        {
            left = new { path = left.Path, size = left.Size }, right = new { path = right.Path, size = right.Size },
            change, insertedLines = inserted, deletedLines = deleted,
            note = left.Partial || right.Partial ? "This package has too many exports; only its first page was compared. Pass objectName to compare one export." : null,
            data = Paginate(lines, offset, limit)
        };
    }

    private sealed record DiffSide(string Path, long? Size, string Text, bool Partial);

    private static DiffSide ReadDiffSide(McpSession s, string path, string objectName)
    {
        GameFile file;
        try
        {
            file = File(s, path);
        }
        catch (KeyNotFoundException)
        {
            return new DiffSide(null, null, null, false); // 片方のビルドにしか無い
        }

        CheckSize(file);
        if (!string.IsNullOrWhiteSpace(objectName))
        {
            if (!file.IsUePackage) throw new ArgumentException("objectName applies to Unreal packages only.");
            var export = LoadPackage(s, file).GetExports().FirstOrDefault(e => e.Name.Equals(objectName, StringComparison.OrdinalIgnoreCase));
            return new DiffSide(file.Path, file.Size, export is null ? null : ToJson(export).ToString(), false);
        }

        var text = CUE4ParseViewModel.ExtractTextForDiff(s.Provider, file);
        // 読めなかったときの説明文同士を比べて「同じ」と答えないようにする
        if (text.StartsWith("[Failed to read this file for comparison", StringComparison.Ordinal)) throw new InvalidOperationException($"{s.Id}: {text}");
        if (text.StartsWith("[No diffable text for type", StringComparison.Ordinal)) throw new NotSupportedException(text);
        if (text.Contains('\0')) throw new NotSupportedException("The asset is binary. Compare sha256 from fmodel_asset_info with hash=true instead.");
        return new DiffSide(file.Path, file.Size, text, file.Extension is "uasset" or "umap" && s.Provider.GetLoadPackageResult(file).IsPaginated);
    }

    /// <summary>統合形式 (@@ の見出しと - / + / 空白の行)。変わっていない行は前後 <paramref name="context"/> 行だけ残す</summary>
    private static (List<string> Lines, int Inserted, int Deleted) DiffLines(string left, string right, int context)
    {
        if (left.Count(c => c == '\n') + right.Count(c => c == '\n') > MaxDiffLines)
            throw new ArgumentException("The asset is too large to compare as a whole. Pass objectName to compare one export.");

        var pieces = InlineDiffBuilder.Diff(left, right, false).Lines;
        var result = new List<string>();
        int leftLine = 1, rightLine = 1, inserted = 0, deleted = 0, lastChange = int.MinValue / 2, nextChange = -1, printed = -1;
        for (var i = 0; i < pieces.Count; i++)
        {
            var type = pieces[i].Type;
            if (type != ChangeType.Unchanged) lastChange = i;
            if (nextChange < i)
                for (nextChange = i; nextChange < pieces.Count && pieces[nextChange].Type == ChangeType.Unchanged;) nextChange++;

            if (i - lastChange <= context || (nextChange < pieces.Count && nextChange - i <= context))
            {
                if (printed != i - 1 || result.Count == 0) result.Add($"@@ -{leftLine} +{rightLine} @@");
                printed = i;
                var text = pieces[i].Text ?? string.Empty;
                if (text.Length > MaxDiffLineChars) text = text[..MaxDiffLineChars] + "...";
                result.Add((type switch { ChangeType.Inserted => "+", ChangeType.Deleted => "-", _ => " " }) + text);
            }

            if (type == ChangeType.Inserted) inserted++;
            else if (type == ChangeType.Deleted) deleted++;
            if (type != ChangeType.Inserted) leftLine++;
            if (type != ChangeType.Deleted) rightLine++;
        }

        return (result, inserted, deleted);
    }
}
