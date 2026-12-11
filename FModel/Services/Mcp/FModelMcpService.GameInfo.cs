using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FModel.Services.GameInfo;
using FModel.Settings;

namespace FModel.Services.Mcp;

/// <summary>画面の「ゲーム情報」と同じ診断</summary>
public sealed partial class FModelMcpService
{
    public Task<object> GameInfo(string id, CancellationToken ct) => InSession(id, s =>
    {
        var directory = s.IsLive
            ? UserSettings.Default.CurrentDir
            : UserSettings.Default.PerDirectory.Values.FirstOrDefault(d => SameDirectory(d.GameDirectory, s.Directory));
        var report = GameInfoCollector.Collect(new GameInfoContext(s.Provider, directory,
            s.IsLive ? Cue4Parse.MappingsFilePath : s.MappingsPath, s.IsLive ? Cue4Parse.LiveBuildVersion : null), ct);
        return new
        {
            configuredGame = s.Provider.Versions.Game.ToString(),
            warnings = report.Warnings,
            sections = report.Sections.Select(section => new
            {
                title = section.Title,
                rows = section.Rows.Select(r => new { label = r.Label, value = r.Value, severity = r.Severity.ToString(), note = r.Note }).ToArray()
            }).ToArray()
        };
    }, ct);
}
