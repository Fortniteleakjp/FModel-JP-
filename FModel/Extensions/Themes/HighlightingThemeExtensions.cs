using System.Collections.Generic;
using System.Windows;
using FModel.Settings;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Highlighting;
using static FModel.Extensions.AvalonExtensions;
using static FModel.Extensions.Themes.JsonHighlightThemes;

namespace FModel.Extensions.Themes;

public static class HighlightingThemeExtensions
{
    public static void ApplyJsonTheme(this IHighlightingDefinition highlighter, EJsonHighlightTheme theme)
    {
        var palette = Get(theme);

        Apply(highlighter, "FieldName", palette.FieldName);
        Apply(highlighter, "String", palette.String);
        Apply(highlighter, "Number", palette.Number);
        Apply(highlighter, "Bool", palette.Bool);
        Apply(highlighter, "Null", palette.Null);
        Apply(highlighter, "Punctuation", palette.Punctuation);
        Apply(highlighter, "Escape", palette.Escape);
    }

    private static readonly Dictionary<HighlightingColor, HighlightingBrush> _darkForegrounds = new();

    /// <summary>
    /// JSON 以外のハイライトの色をテーマに合わせる。xshd の色はダーク用なので、元の色を覚えておいて切り替える
    /// </summary>
    public static IHighlightingDefinition ApplyAppTheme(this IHighlightingDefinition highlighter)
    {
        foreach (var namedColor in highlighter.NamedHighlightingColors)
        {
            if (!_darkForegrounds.TryGetValue(namedColor, out var dark))
                _darkForegrounds[namedColor] = dark = namedColor.Foreground;

            namedColor.Foreground = dark?.GetColor(null) is { } color ? new SimpleHighlightingBrush(ForTheme(color)) : dark;
        }

        return highlighter;
    }

    // ホワイトのテーマでは、明るすぎる色を白い背景で読める明るさまで落とす（色合いは変えない）
    public static Color ForTheme(Color color, double maxLuminance = 0.40)
    {
        if (UserSettings.Default.Theme != ETheme.White)
            return color;

        var luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255;
        if (luminance <= maxLuminance)
            return color;

        var scale = maxLuminance / luminance;
        return Color.FromArgb(color.A, (byte) (color.R * scale), (byte) (color.G * scale), (byte) (color.B * scale));
    }

    private static void Apply(IHighlightingDefinition highlighter, string name, HighlightColor color)
    {
        var namedColor = highlighter.GetNamedColor(name);
        if (namedColor is null)
            return;

        namedColor.Foreground = new SimpleHighlightingBrush(ForTheme((Color) ColorConverter.ConvertFromString(color.Foreground)));
        namedColor.FontWeight = color.Bold ? FontWeights.Bold : null;
        namedColor.FontStyle = color.Italic ? FontStyles.Italic : null;
    }
}
