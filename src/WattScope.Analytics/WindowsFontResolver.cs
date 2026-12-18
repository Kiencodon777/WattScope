using PdfSharp.Fonts;

namespace WattScope.Analytics;

public sealed class WindowsFontResolver : IFontResolver
{
    public static WindowsFontResolver Instance { get; } = new();

    private static readonly object InitLock = new();
    private readonly string _fontsDir;

    public string DefaultFontName => "Segoe UI";

    public WindowsFontResolver(string? fontsDirectory = null)
    {
        _fontsDir = !string.IsNullOrWhiteSpace(fontsDirectory)
            ? fontsDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
    }

    public static void EnsureRegistered()
    {
        lock (InitLock)
        {
            if (GlobalFontSettings.FontResolver is null)
            {
                GlobalFontSettings.FontResolver = Instance;
            }
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic)
    {
        var normalized = (familyName ?? DefaultFontName).Trim().ToLowerInvariant();
        var suffix = (bold, italic) switch
        {
            (true, true) => "bi",
            (true, false) => "b",
            (false, true) => "i",
            _ => "r"
        };

        var faceKey = normalized switch
        {
            "arial" => $"arial-{suffix}",
            "tahoma" => $"tahoma-{suffix}",
            "consolas" => $"consolas-{suffix}",
            _ => $"segoeui-{suffix}"
        };

        return new FontResolverInfo(faceKey);
    }

    public byte[]? GetFont(string faceName)
    {
        var candidates = faceName.ToLowerInvariant() switch
        {
            "segoeui-b" => new[] { "segoeuib.ttf", "arialbd.ttf", "tahomabd.ttf", "segoeui.ttf" },
            "segoeui-i" => new[] { "segoeuii.ttf", "ariali.ttf", "segoeui.ttf" },
            "segoeui-bi" => new[] { "segoeuiz.ttf", "arialbi.ttf", "segoeuib.ttf", "segoeui.ttf" },
            "segoeui-r" => new[] { "segoeui.ttf", "arial.ttf", "tahoma.ttf" },

            "arial-b" => new[] { "arialbd.ttf", "segoeuib.ttf", "arial.ttf" },
            "arial-i" => new[] { "ariali.ttf", "segoeuii.ttf", "arial.ttf" },
            "arial-bi" => new[] { "arialbi.ttf", "segoeuiz.ttf", "arial.ttf" },
            "arial-r" => new[] { "arial.ttf", "segoeui.ttf", "tahoma.ttf" },

            "tahoma-b" or "tahoma-bi" => new[] { "tahomabd.ttf", "segoeuib.ttf", "tahoma.ttf" },
            "tahoma-r" or "tahoma-i" => new[] { "tahoma.ttf", "segoeui.ttf", "arial.ttf" },

            "consolas-b" => new[] { "consolab.ttf", "consola.ttf", "segoeuib.ttf" },
            "consolas-i" => new[] { "consolai.ttf", "consola.ttf", "segoeui.ttf" },
            "consolas-bi" => new[] { "consolaz.ttf", "consola.ttf", "segoeuib.ttf" },
            "consolas-r" => new[] { "consola.ttf", "cour.ttf", "segoeui.ttf" },

            _ => new[] { "segoeui.ttf", "arial.ttf", "tahoma.ttf" }
        };

        foreach (var file in candidates)
        {
            var fullPath = Path.Combine(_fontsDir, file);
            if (File.Exists(fullPath))
            {
                return File.ReadAllBytes(fullPath);
            }
        }

        // Fallback: scan Windows Fonts directory for any TrueType Unicode font
        if (Directory.Exists(_fontsDir))
        {
            var anyTtf = Directory.EnumerateFiles(_fontsDir, "*.ttf").FirstOrDefault();
            if (anyTtf is not null)
            {
                return File.ReadAllBytes(anyTtf);
            }
        }

        throw new FileNotFoundException($"No TrueType font files found in '{_fontsDir}' for face '{faceName}'.");
    }
}
