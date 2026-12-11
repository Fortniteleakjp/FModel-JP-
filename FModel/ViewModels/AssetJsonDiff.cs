using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace FModel.ViewModels;

/// <summary>
/// アセットの JSON（エクスポートの配列）を、エクスポートとプロパティの単位で比べる。
/// 行の差分では、どのエクスポートのどのプロパティが変わったのか分かりにくいため。
/// </summary>
public static class AssetJsonDiff
{
    /// <summary>'~'（値が変わった）、'+'（増えた）、'-'（無くなった）。<see cref="Path"/> はエクスポートの中での場所</summary>
    public record Change(char Kind, IReadOnlyList<string> Path, JToken Old, JToken New);

    /// <summary>1 つのエクスポートの変化。<see cref="Kind"/> が '+' か '-' ならエクスポートごと増えた・無くなった</summary>
    public record ExportChanges(string Name, string Type, char Kind, IReadOnlyList<Change> Changes);

    // LCS の表がこれより大きくなる配列は、先頭から順に比べる
    private const int MaxLcsCells = 4_000_000;

    public static List<ExportChanges> Compare(JArray oldExports, JArray newExports)
    {
        var result = new List<ExportChanges>();
        var oldByKey = KeyByName(oldExports);
        var newByKey = KeyByName(newExports);

        foreach (var (key, newExport) in newByKey)
        {
            if (!oldByKey.TryGetValue(key, out var oldExport))
            {
                result.Add(new ExportChanges(NameOf(newExport), TypeOf(newExport), '+', []));
                continue;
            }

            var changes = new List<Change>();
            Diff([], oldExport, newExport, changes);
            if (changes.Count > 0)
                result.Add(new ExportChanges(NameOf(newExport), TypeOf(newExport), '~', changes));
        }

        foreach (var (key, oldExport) in oldByKey)
        {
            if (!newByKey.ContainsKey(key))
                result.Add(new ExportChanges(NameOf(oldExport), TypeOf(oldExport), '-', []));
        }

        return result;
    }

    private static string NameOf(JToken token) => (token as JObject)?["Name"]?.Type == JTokenType.String ? (string) token["Name"] : null;
    private static string TypeOf(JToken token) => (token as JObject)?["Type"]?.Type == JTokenType.String ? (string) token["Type"] : null;

    /// <summary>名前（同じ名前が続くときは "名前#2"）で引けるようにする。並びは元の順</summary>
    private static List<(string Key, JToken Value)> KeyList(JArray array)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<(string, JToken)>();
        foreach (var item in array)
        {
            var name = NameOf(item) ?? string.Empty;
            var count = seen[name] = seen.GetValueOrDefault(name) + 1;
            result.Add((count == 1 ? name : $"{name}#{count}", item));
        }

        return result;
    }

    private static Dictionary<string, JToken> KeyByName(JArray array)
    {
        var result = new Dictionary<string, JToken>(StringComparer.Ordinal);
        foreach (var (key, value) in KeyList(array))
            result[key] = value;
        return result;
    }

    private static void Diff(List<string> path, JToken oldToken, JToken newToken, List<Change> changes)
    {
        if (JToken.DeepEquals(oldToken, newToken) || IsSameReference(oldToken, newToken))
            return;

        // 参照（ObjectName と ObjectPath）は、2 つに分けずに 1 つの変化として出す
        if (IsReference(oldToken) && IsReference(newToken))
        {
            changes.Add(new Change('~', path, oldToken, newToken));
            return;
        }

        switch (oldToken, newToken)
        {
            case (JObject oldObject, JObject newObject):
                foreach (var property in newObject.Properties())
                {
                    var child = With(path, property.Name);
                    if (oldObject.TryGetValue(property.Name, out var oldValue))
                        Diff(child, oldValue, property.Value, changes);
                    else
                        changes.Add(new Change('+', child, null, property.Value));
                }

                foreach (var property in oldObject.Properties())
                {
                    if (!newObject.ContainsKey(property.Name))
                        changes.Add(new Change('-', With(path, property.Name), property.Value, null));
                }
                break;

            case (JArray oldArray, JArray newArray):
                DiffArray(path, oldArray, newArray, changes);
                break;

            default:
                changes.Add(new Change('~', path, oldToken, newToken));
                break;
        }
    }

    private static void DiffArray(List<string> path, JArray oldArray, JArray newArray, List<Change> changes)
    {
        // 名前の付いた要素（プロパティの定義など）は名前で突き合わせる
        if (IsNamed(oldArray) && IsNamed(newArray))
        {
            var oldByKey = KeyByName(oldArray);
            var newKeys = KeyList(newArray);
            foreach (var (key, value) in newKeys)
            {
                if (oldByKey.TryGetValue(key, out var oldValue))
                    Diff(With(path, key), oldValue, value, changes);
                else
                    changes.Add(new Change('+', With(path, key), null, value));
            }

            var newKeySet = newKeys.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var (key, value) in KeyList(oldArray))
            {
                if (!newKeySet.Contains(key))
                    changes.Add(new Change('-', With(path, key), value, null));
            }
            return;
        }

        if (oldArray.Count == newArray.Count || (long) oldArray.Count * newArray.Count > MaxLcsCells)
        {
            var common = Math.Min(oldArray.Count, newArray.Count);
            for (var i = 0; i < common; i++)
                Diff(With(path, $"[{i}]"), oldArray[i], newArray[i], changes);
            for (var i = common; i < newArray.Count; i++)
                changes.Add(new Change('+', With(path, $"[{i}]"), null, newArray[i]));
            for (var i = common; i < oldArray.Count; i++)
                changes.Add(new Change('-', With(path, $"[{i}]"), oldArray[i], null));
            return;
        }

        // 要素の数が違うときは、同じ要素を最長共通部分列で揃え、間に挟まった要素は順に組にして比べる
        var lengths = new int[oldArray.Count + 1, newArray.Count + 1];
        for (var i = oldArray.Count - 1; i >= 0; i--)
        for (var j = newArray.Count - 1; j >= 0; j--)
            lengths[i, j] = JToken.DeepEquals(oldArray[i], newArray[j]) ? lengths[i + 1, j + 1] + 1 : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        int a = 0, b = 0;
        var removed = new List<int>();
        var added = new List<int>();
        while (a < oldArray.Count || b < newArray.Count)
        {
            if (a < oldArray.Count && b < newArray.Count && JToken.DeepEquals(oldArray[a], newArray[b]))
            {
                Flush();
                a++;
                b++;
            }
            else if (b >= newArray.Count || (a < oldArray.Count && lengths[a + 1, b] >= lengths[a, b + 1]))
                removed.Add(a++);
            else
                added.Add(b++);
        }
        Flush();

        void Flush()
        {
            var pairs = Math.Min(removed.Count, added.Count);
            for (var k = 0; k < pairs; k++)
                Diff(With(path, $"[{added[k]}]"), oldArray[removed[k]], newArray[added[k]], changes);
            foreach (var k in added.Skip(pairs))
                changes.Add(new Change('+', With(path, $"[{k}]"), null, newArray[k]));
            foreach (var k in removed.Skip(pairs))
                changes.Add(new Change('-', With(path, $"[{k}]"), oldArray[k], null));
            removed.Clear();
            added.Clear();
        }
    }

    /// <summary>
    /// 同じエクスポートを指す参照か。参照先のパスの末尾の ".110" はパッケージの中でのエクスポートの番号で、
    /// ほかのエクスポートが増えたり減ったりするだけで振り直されるため、比べない
    /// </summary>
    private static bool IsSameReference(JToken oldToken, JToken newToken) =>
        IsReference(oldToken) && IsReference(newToken) &&
        (string) oldToken["ObjectName"] == (string) newToken["ObjectName"] &&
        WithoutIndex((string) oldToken["ObjectPath"]) == WithoutIndex((string) newToken["ObjectPath"]);

    /// <summary>CUE4Parse の参照の形 { "ObjectName": "Class'Name'", "ObjectPath": "/Game/Foo.12" } か</summary>
    public static bool IsReference(JToken token) =>
        token is JObject { Count: 2 } value &&
        value["ObjectName"] is JValue { Type: JTokenType.String } &&
        value["ObjectPath"] is JValue { Type: JTokenType.String };

    /// <summary>
    /// 参照を "Class'Name' (/Game/Foo)" の形で見せる。エクスポートの番号は外し、
    /// 同じパッケージの中の参照（名前が "Class'Outer:Name'" の形）はパスを省く
    /// </summary>
    public static string ReferenceText(JToken token)
    {
        var name = (string) token["ObjectName"];
        return name.Contains(':') ? name : $"{name} ({WithoutIndex((string) token["ObjectPath"])})";
    }

    private static string WithoutIndex(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot > path.LastIndexOf('/') && dot + 1 < path.Length && path.AsSpan(dot + 1).IndexOfAnyExceptInRange('0', '9') < 0 ? path[..dot] : path;
    }

    private static bool IsNamed(JArray array) => array.Count > 0 && array.All(x => NameOf(x) != null);

    private static List<string> With(List<string> path, string segment) => [..path, segment];
}
