using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using FModel.Extensions.Themes;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace FModel.Extensions;

public sealed record HighlightColor
(
    string Foreground,
    bool Bold = false,
    bool Italic = false
);

public static class AvalonExtensions
{
    private static readonly IHighlightingDefinition _jsonHighlighter = LoadHighlighter("Json.xshd");
    private static readonly IHighlightingDefinition _iniHighlighter = LoadHighlighter("Ini.xshd");
    private static readonly IHighlightingDefinition _xmlHighlighter = LoadHighlighter("Xml.xshd");
    private static readonly IHighlightingDefinition _cppHighlighter = LoadHighlighter("Cpp.xshd");
    private static readonly IHighlightingDefinition _changelogHighlighter = LoadHighlighter("Changelog.xshd");
    private static readonly IHighlightingDefinition _verseHighlighter = LoadHighlighter("Verse.xshd");
    private static readonly IHighlightingDefinition _luaHighlighter = LoadHighlighter("Lua.xshd");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IHighlightingDefinition LoadHighlighter(string resourceName)
    {
        var executingAssembly = Assembly.GetExecutingAssembly();
        using var stream = executingAssembly.GetManifestResourceStream($"{executingAssembly.GetName().Name}.Resources.{resourceName}");
        using var reader = new XmlTextReader(stream);
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }

    /// <summary>
    /// テーマを切り替えたとき、開いているタブのハイライトの色も切り替える
    /// </summary>
    public static void ApplyTheme()
    {
        _jsonHighlighter.ApplyJsonTheme(Settings.UserSettings.Default.JsonHighlightTheme);
        foreach (var highlighter in new[] { _iniHighlighter, _xmlHighlighter, _cppHighlighter, _changelogHighlighter, _verseHighlighter, _luaHighlighter })
            highlighter.ApplyAppTheme();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IHighlightingDefinition HighlighterSelector(string ext)
    {
        switch (ext)
        {
            case "lua":
            case "luac":
                return _luaHighlighter.ApplyAppTheme();
            case "ini":
            case "csv":
                return _iniHighlighter.ApplyAppTheme();
            case "xml":
            case "tps":
                return _xmlHighlighter.ApplyAppTheme();
            case "h":
            case "cpp":
                return _cppHighlighter.ApplyAppTheme();
            case "changelog":
                return _changelogHighlighter.ApplyAppTheme();
            case "verse":
                return _verseHighlighter.ApplyAppTheme();
            case "bat":
            case "txt":
            case "pem":
            case "js":
            case "po":
                return null;
            default:
                _jsonHighlighter.ApplyJsonTheme(Settings.UserSettings.Default.JsonHighlightTheme);
                return _jsonHighlighter;
        }
    }
}
