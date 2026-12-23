using System.Collections.Generic;
using J = Newtonsoft.Json.JsonPropertyAttribute;

namespace FModel.Api.Models;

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
    /// <summary>added / removed のときの、そのファイルの行数</summary>
    [J("lines")] public int? LineCount { get; set; }
    /// <summary>binary のときの、バイト単位の違い</summary>
    [J("difference")] public FljpByteDifference Difference { get; set; }
    /// <summary>アセットを JSON にできなかったときの理由</summary>
    [J("oldError")] public string OldError { get; set; }
    [J("newError")] public string NewError { get; set; }
    [J("hunks")] public List<FljpDiffHunk> Hunks { get; set; } = [];
}

public class FljpByteDifference
{
    [J("oldBytes")] public long OldBytes { get; set; }
    [J("newBytes")] public long NewBytes { get; set; }
    [J("differingBytes")] public long DifferingBytes { get; set; }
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

/// <summary>export で取った .locres（名前空間 → キー → 文字列）。取れなかったときは <see cref="Error"/> に理由が入る</summary>
public class FljpLocresResult
{
    public Dictionary<string, Dictionary<string, string>> Entries { get; init; }
    public string Error { get; init; }

    public bool IsSuccess => Entries != null;
}

/// <summary>export で取ったアセットの JSON（エクスポートの配列）。取れなかったときは <see cref="Error"/> に理由が入る</summary>
public class FljpAssetJsonResult
{
    public Newtonsoft.Json.Linq.JArray Exports { get; init; }
    public string Error { get; init; }

    public bool IsSuccess => Exports != null;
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

/// <summary>FLJP API の GET /api/v1/changes/list の 1 ページ分の応答</summary>
public class FljpChangeListPage
{
    [J("summary")] public FljpChangeListSummary Summary { get; set; }
    [J("totalPages")] public int TotalPages { get; set; }
    [J("currentPage")] public int CurrentPage { get; set; }
    [J("changes")] public List<FljpChangedFile> Changes { get; set; } = [];
    /// <summary>contentOnly を付けたときの、中身の比較の進み具合</summary>
    [J("contentCheck")] public FljpContentCheck ContentCheck { get; set; }
}

public class FljpContentCheck
{
    /// <summary>まだ比べていないので、一覧に入っていないファイルの数</summary>
    [J("pending")] public int Pending { get; set; }
}

public class FljpChangeListSummary
{
    [J("from")] public string From { get; set; }
    [J("to")] public string To { get; set; }
    [J("added")] public int Added { get; set; }
    [J("removed")] public int Removed { get; set; }
    [J("modified")] public int Modified { get; set; }
    [J("truncated")] public bool Truncated { get; set; }
}

public class FljpChangedFile
{
    [J("path")] public string Path { get; set; }
    /// <summary>added / removed / modified</summary>
    [J("kind")] public string Kind { get; set; }
    [J("oldSize")] public long? OldSize { get; set; }
    [J("newSize")] public long? NewSize { get; set; }
    [J("oldArchive")] public string OldArchive { get; set; }
    [J("newArchive")] public string NewArchive { get; set; }

    public string Archive => NewArchive ?? OldArchive;
}

/// <summary>changes/list の全ページをまとめた結果。取れなかったときは <see cref="Error"/> に理由が入る</summary>
public class FljpChangeListResult
{
    public FljpChangeListSummary Summary { get; init; }
    public List<FljpChangedFile> Changes { get; init; } = [];
    /// <summary>API がまだ中身を比べていないので、一覧に入っていないファイルの数</summary>
    public int Pending { get; init; }
    public string Error { get; init; }

    public bool IsSuccess => Summary != null;
}
