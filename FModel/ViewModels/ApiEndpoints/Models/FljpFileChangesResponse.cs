using System.Collections.Generic;
using J = Newtonsoft.Json.JsonPropertyAttribute;

namespace FModel.ViewModels.ApiEndpoints.Models;

/// <summary>FLJP API の GET /api/v1/changes/file（format=json）の応答</summary>
public class FljpFileChanges
{
    [J("from")] public string From { get; set; }
    [J("to")] public string To { get; set; }
    [J("path")] public string Path { get; set; }
    /// <summary>modified / unchanged / added / removed / binary</summary>
    [J("change")] public string Change { get; set; }
    /// <summary>package-json（アセットを JSON にして比較）か text</summary>
    [J("comparedAs")] public string ComparedAs { get; set; }
    [J("addedLines")] public int AddedLines { get; set; }
    [J("removedLines")] public int RemovedLines { get; set; }
    [J("truncated")] public bool Truncated { get; set; }
    [J("message")] public string Message { get; set; }
    [J("hunks")] public List<FljpDiffHunk> Hunks { get; set; } = [];
}

public class FljpDiffHunk
{
    /// <summary>"@@ -12,7 +12,8 @@" の形</summary>
    [J("header")] public string Header { get; set; }
    /// <summary>先頭 1 文字が ' '（共通）、'-'（比較元だけ）、'+'（比較先だけ）</summary>
    [J("lines")] public List<string> Lines { get; set; } = [];
}

/// <summary>比較できなかったときに返る ProblemDetails</summary>
public class FljpProblem
{
    [J("title")] public string Title { get; set; }
    [J("detail")] public string Detail { get; set; }
}

/// <summary>changes/file の結果。比較できなかったときは <see cref="Error"/> に理由が入る</summary>
public class FljpFileChangesResult
{
    public FljpFileChanges Changes { get; init; }
    public string Error { get; init; }

    public bool IsSuccess => Changes != null;
}

/// <summary>FLJP API の GET /api/v1/versions の応答</summary>
public class FljpVersions
{
    [J("liveBuild")] public string LiveBuild { get; set; }
    [J("previousBuild")] public string PreviousBuild { get; set; }
    [J("builds")] public List<FljpBuild> Builds { get; set; } = [];
}

public class FljpBuild
{
    /// <summary>"++Fortnite+Release-44.00-CL-61084164-Windows" の形</summary>
    [J("build")] public string Build { get; set; }
    [J("version")] public string Version { get; set; }
    [J("changelist")] public string Changelist { get; set; }
    [J("readable")] public bool Readable { get; set; }
}
