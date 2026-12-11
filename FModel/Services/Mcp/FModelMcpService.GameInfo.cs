using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FModel.Services.GameInfo;
using FModel.Settings;

namespace FModel.Services.Mcp;

/// <summary>画面の「ゲーム情報」と同じ診断と、マッピングの型の検索</summary>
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

    public Task<object> SearchMappings(string id, string query, string kind, string property, string typeName, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        ValidatePage(offset, limit);
        if (kind is not ("any" or "struct" or "enum")) throw new ArgumentException("kind must be any, struct or enum.");
        var mappings = s.Provider.MappingsContainer?.MappingsForGame
                       ?? throw new InvalidOperationException("No mappings are loaded in this session. fmodel_game_info shows whether the game needs them.");
        var entries = MappingsInspector.BuildEntries(mappings);

        if (!string.IsNullOrWhiteSpace(typeName))
        {
            // マッピングの名前には C++ の接頭辞が無いので、AActor / FVector / EFoo の書き方でも探す
            var entry = entries.Find(e => e.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase))
                        ?? entries.Find(e => typeName[0] is 'A' or 'U' or 'F' && e.Name.Equals(typeName[1..], StringComparison.OrdinalIgnoreCase))
                        ?? throw new KeyNotFoundException("Type not found in the mappings. Search with query first.");
            return new
            {
                name = entry.Name, kind = entry.Kind, superType = entry.SuperType, definition = MappingsInspector.Describe(mappings, entry),
                derivedTypes = Paginate(entries.Where(e => entry.Name.Equals(e.SuperType, StringComparison.OrdinalIgnoreCase)).Select(e => e.Name).ToArray(), offset, limit)
            };
        }

        string[] Members(MappingTypeEntry e) => string.IsNullOrEmpty(property) ? null
            : (e.IsEnum ? mappings.Enums[e.Name].Values : mappings.Types[e.Name].Properties.Values.Select(p => p.Name))
            .Where(n => Contains(n, property)).Distinct().ToArray();

        var rows = entries.Where(e => (kind == "any" || kind == e.Kind) && Contains(e.Name, query))
            .Select(e => new { name = e.Name, kind = e.Kind, count = e.Count, superType = e.SuperType, matches = Members(e) })
            .Where(e => e.matches is not { Length: 0 }).ToArray();
        return new { structs = mappings.Types.Count, enums = mappings.Enums.Count, data = Paginate(rows, offset, limit) };
    }, ct);
}
