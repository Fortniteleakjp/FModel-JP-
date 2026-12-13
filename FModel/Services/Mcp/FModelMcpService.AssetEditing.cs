using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FModel.Services.AssetEditing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FModel.Services.Mcp;

/// <summary>
/// 画面の「JSON を編集して .uasset に書き戻す」を MCP から使う。画面と同じ JSON（パッケージの export の配列）に
/// JSON ポインターで値を置き換え、<see cref="EditedAssetWriter"/> で書き出して読み直した結果を返す。
/// 書き出し先は Output/MCP の新しいフォルダーで、ゲームのファイルは変更しない
/// </summary>
public sealed partial class FModelMcpService
{
    private const int MaxJsonEdits = 200;

    public Task<object> WriteEditedAsset(string id, string path, McpJsonEdit[] edits, CancellationToken ct)
    {
        if (edits is not { Length: > 0 } || edits.Length > MaxJsonEdits)
            throw new ArgumentException($"edits must contain 1..{MaxJsonEdits} items.");
        if (edits.Any(e => string.IsNullOrEmpty(e?.Pointer) || e.Value.ValueKind == System.Text.Json.JsonValueKind.Undefined))
            throw new ArgumentException("Every edit needs a pointer and a value.");

        return InSession(id, s =>
        {
            var file = File(s, path);
            if (!file.IsUePackage) throw new NotSupportedException("Only Unreal packages can be written back.");
            CheckSize(file);
            McpPathPolicy.ValidateRelative(file.Path);

            // 画面で全 export を表示したときと同じ JSON を土台にする（日付などの文字列を変えないよう、そのまま読む）
            var original = JsonConvert.SerializeObject(s.Provider.LoadPackage(file).GetExports(), Formatting.Indented);
            var document = JToken.ReadFrom(new JsonTextReader(new StringReader(original)) { DateParseHandling = DateParseHandling.None });
            foreach (var edit in edits)
            {
                ct.ThrowIfCancellationRequested();
                // 先頭は export の番号。export ごと差し替えると書き戻せないので、その中の値だけを置き換える
                if (edit.Pointer.Count(c => c == '/') < 2)
                    throw new ArgumentException($"Pointer '{edit.Pointer}' must select a value inside an export, for example /0/Properties/MaxHealth.");

                JsonPointer(document, edit.Pointer).Replace(JToken.Parse(edit.Value.GetRawText()));
            }

            var output = McpPathPolicy.NewOutputDirectory("edit");
            var report = EditedAssetWriter.Write(new EditedAssetWriter.Request
            {
                Provider = s.Provider,
                Entry = file,
                OriginalJson = original,
                EditedJson = document.ToString(Formatting.Indented),
                ExportStart = 0,
                OutputDirectory = output
            });

            return new
            {
                path = file.Path,
                success = !report.HasErrors,
                verified = report.Verified,
                outputDirectory = output,
                files = report.OutputFiles.Select(f => Path.GetRelativePath(output, f).Replace('\\', '/')).ToArray(),
                changes = report.Changes,
                warnings = report.Warnings,
                errors = report.Errors,
                verificationMismatches = report.VerificationMismatches,
                sideEffects = report.SideEffects,
                note = "Files are written next to the game's folder structure under outputDirectory; the game itself is unchanged. Check verified and verificationMismatches before using them."
            };
        }, ct);
    }
}
