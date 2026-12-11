using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Wwise;

namespace FModel.Services.Mcp;

/// <summary>
/// ゲーム全体を調べる検索 (参照元・使用箇所)。初回は数分かかることがあり、AI クライアントの応答待ちの上限を超えるので、
/// 検索は裏で続けて <see cref="LookupWait"/> ごとに途中経過を返す。同じ引数でもう一度呼ぶと続きを待ち、終わっていれば結果を返す。
/// ページングも同じ結果を使い回す。
/// </summary>
public sealed partial class FModelMcpService
{
    private const int MaxLookups = 8;
    private static readonly TimeSpan LookupWait = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, McpLookup> _lookups = new();

    /// <returns>検索結果。まだ終わっていなければ Pending に途中経過</returns>
    private async Task<(T Result, object Pending)> Lookup<T>(McpSession s, string title, string arguments, Func<McpLookup, T> run, CancellationToken ct) where T : class
    {
        var key = $"{s.Id}|{s.Provider.Files.Count}|{title}|{arguments}";
        McpLookup lookup;
        lock (_lookups)
        {
            if (!_lookups.TryGetValue(key, out lookup))
            {
                foreach (var old in _lookups.Where(l => l.Value.Task.IsCompleted).OrderBy(l => l.Value.StartedAt)
                             .Take(_lookups.Count - MaxLookups + 1).Select(l => l.Key).ToArray())
                    _lookups.Remove(old);

                lookup = _lookups[key] = new McpLookup(s.Id);
                lookup.Task = Task.Run(() => RunLookup(s, title, lookup, run));
            }
        }

        await Task.WhenAny(lookup.Task, Task.Delay(LookupWait, ct));
        ct.ThrowIfCancellationRequested();
        if (!lookup.Task.IsCompleted)
        {
            return (null, new
            {
                status = "running", progress = lookup.Progress, elapsedSeconds = (int) (DateTimeOffset.UtcNow - lookup.StartedAt).TotalSeconds,
                note = "The search continues in FModel. Call the same tool again with the same arguments to keep waiting and get the result. The user can cancel it from FModel's status bar."
            });
        }

        if (!lookup.Task.IsCompletedSuccessfully)
        {
            lock (_lookups)
                if (_lookups.TryGetValue(key, out var failed) && failed == lookup) _lookups.Remove(key);
            if (lookup.Task.IsCanceled) throw new InvalidOperationException("The search was cancelled in FModel.");
        }

        return ((T) await lookup.Task, null);
    }

    private static async Task<object> RunLookup<T>(McpSession s, string title, McpLookup lookup, Func<McpLookup, T> run) where T : class
    {
        // live は画面の検索と同じく、他のツールと並行して動かす。追加セッションは検索中に破棄されないよう Gate を持つ
        if (!s.IsLive) await s.Gate.WaitAsync(lookup.Cancellation.Token);
        try
        {
            if (s.Closed) throw new InvalidOperationException("Session is closed.");
            using var job = BackgroundJobs.Start($"MCP: {title}", lookup.Cancellation);
            lookup.Job = job;
            return run(lookup);
        }
        finally
        {
            if (!s.IsLive) s.Gate.Release();
        }
    }

    /// <summary>閉じるセッションの検索を止め、結果 (プロバイダを掴んでいる) を手放す</summary>
    private void CancelLookups(string sessionId)
    {
        lock (_lookups)
        {
            foreach (var (key, lookup) in _lookups.Where(l => l.Value.SessionId == sessionId).ToArray())
            {
                lookup.Cancellation.Cancel();
                _lookups.Remove(key);
            }
        }
    }

    /// <summary>
    /// pak / ルーズファイルの参照元。コンテナヘッダが無いので全パッケージのインポートを 1 度だけ読む
    /// (参照ビューアと同じ <see cref="PackageReferenceGraph"/>、索引はプロバイダごとに共有)
    /// </summary>
    private async Task<object> LegacyReferencers(McpSession s, GameFile file, int offset, int limit, CancellationToken ct)
    {
        var (referencers, pending) = await Lookup(s, "package references", file.Path, l =>
            PackageReferenceGraph.Get(s.Provider).FindReferencers([new PackageKey(null, file.Path)], l, l.Cancellation.Token), ct);
        return pending ?? new
        {
            source = "package import maps", completeSoftReferenceGraph = false,
            data = Paginate(referencers.Select(r => Info(r.File)).ToArray(), offset, limit)
        };
    }

    /// <summary>Blueprint のメンバーがどこで使われているか (<see cref="MemberUsageLookup"/>。画面の検索と索引を共有する)</summary>
    public async Task<object> MemberUsages(string id, string member, string kind, string scope, int offset, int limit, CancellationToken ct)
    {
        ValidatePage(offset, limit);
        if (!Enum.TryParse<EMemberKind>(kind, true, out var memberKind) || !Enum.IsDefined(memberKind))
            throw new ArgumentException("kind must be any, function or variable.");
        if (!MemberUsageQuery.TryParse(member, memberKind, scope, out var query))
            throw new ArgumentException("member must be Name, Class:Name, /Script/Module.Class:Name or /Game/Path/BP_Foo.BP_Foo_C:Name.");

        var s = (McpSession) await InSession(id, session => session, ct);
        var (result, pending) = await Lookup(s, "member usages", $"{query}|{memberKind}|{query.Scope}|{s.Provider.ReadScriptData}", l =>
            MemberUsageLookup.Run(s.Provider, query, l, l.Cancellation.Token), ct);
        return pending ?? new
        {
            member = result.Query.ToString(), scannedPackages = result.ScannedCount, candidates = result.CandidateCount,
            onDemandSkipped = result.OnDemandSkippedCount, onDemandHeaderOnly = result.OnDemandImportCount,
            notes = result.Notes.Select(n => n.ToString()).ToArray(),
            byKind = result.Usages.GroupBy(u => u.Kind).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            data = Paginate(result.Usages.Select(u => new
            {
                path = u.Path, kind = u.Kind.ToString(), member = u.Member, usedIn = u.UsedIn, functionName = u.FunctionName,
                count = u.Count, exact = u.IsExact
            }).ToArray(), offset, limit)
        };
    }

    /// <summary>音がどこで使われているか (<see cref="AudioReverseLookup"/>。画面の「音の使用箇所」と同じ)</summary>
    public async Task<object> AudioUsages(string id, string path, string audioName, int offset, int limit, CancellationToken ct)
    {
        ValidatePage(offset, limit);
        if (string.IsNullOrWhiteSpace(audioName)) audioName = null;

        McpSession s = null;
        var file = (GameFile) await InSession(id, session => File(s = session, path), ct);
        var (result, pending) = await Lookup(s, "audio usages", $"{file.Path}|{audioName}", l => s.IsLive
            ? AudioReverseLookup.Run(Cue4Parse, file, audioName, l.Cancellation.Token)
            : AudioReverseLookup.Run(s.Provider, () => new WwiseProvider(s.Provider, s.Directory), file, audioName, l.Cancellation.Token), ct);
        return pending ?? new
        {
            target = result.TargetName, mediaIds = result.MediaIds, indexedWwiseEvents = result.IndexedEventCount,
            maxDepth = AudioReverseLookup.MaxDepth, notes = result.Notes.Select(n => n.ToString()).ToArray(),
            data = Paginate(result.Usages.Select(u => new
            {
                path = u.Path, name = u.Name, className = u.ClassName, depth = u.Depth, via = u.Via, detail = u.Detail, wwiseEvent = u.IsWwiseEvent
            }).ToArray(), offset, limit)
        };
    }
}

/// <summary>裏で続いている検索 1 つ。進捗は MCP の途中経過と FModel のステータスバーの両方に出す</summary>
internal sealed class McpLookup(string sessionId) : IProgress<string>, IProgress<(int Done, int Total)>
{
    public string SessionId { get; } = sessionId;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public CancellationTokenSource Cancellation { get; } = new();
    public Task<object> Task { get; set; }
    public BackgroundJob Job { get; set; }
    public string Progress { get; private set; }

    public void Report(string value)
    {
        Progress = value;
        Job?.Report(value);
    }

    public void Report((int Done, int Total) value)
    {
        Progress = $"{value.Done:N0} / {value.Total:N0}";
        Job?.Report(value.Done, value.Total, Progress);
    }
}
