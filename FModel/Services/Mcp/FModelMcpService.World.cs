using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FModel.ViewModels;

namespace FModel.Services.Mcp;

/// <summary>レベルに置かれたアクターの一覧 (画面のワールドアウトライナーと同じ)</summary>
public sealed partial class FModelMcpService
{
    public Task<object> LevelActors(string id, string path, string filter, string className, bool includeProperties, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        ValidatePage(offset, limit);
        var file = File(s, path);
        var package = LoadPackage(s, file);
        if (!WorldOutlineBuilder.IsWorld(package)) throw new NotSupportedException("The package is not a level. Search for .umap files.");

        var outline = WorldOutlineBuilder.Build(package, file.Path, null, ct);
        var actors = outline.Roots.SelectMany(r => r.Children)
            .Where(a => (string.IsNullOrEmpty(filter) || a.Matches(filter)) &&
                        (string.IsNullOrEmpty(className) || className.Equals(a.ClassName, StringComparison.OrdinalIgnoreCase)))
            .Select(a => new
            {
                name = a.Name, className = a.ClassName, objectName = a.ObjectName,
                location = a.Location, rotation = a.Rotation, scale = a.Scale,
                properties = includeProperties ? a.Properties.Select(p => new { name = p.Key, value = p.Value }).ToArray() : null
            }).ToArray();

        return new
        {
            path = file.Path, world = outline.WorldName, level = outline.LevelName, actorCount = outline.ActorCount,
            classes = outline.Roots.Take(MaxPageSize).Select(r => new { className = r.Name, count = r.Children.Count }).ToArray(),
            classCount = outline.Roots.Count,
            streamingLevels = outline.StreamingLevels.Take(MaxPageSize).ToArray(), streamingLevelCount = outline.StreamingLevels.Count,
            data = Paginate(actors, offset, limit)
        };
    }, ct);
}
