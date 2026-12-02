using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;

namespace Kagemusha.Services;

public static partial class FlagIconService
{
    private static readonly ConcurrentDictionary<string, ImageSource> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> InFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient FlagHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private static readonly string FlagsCacheDir =
        Path.Combine(AppContext.BaseDirectory, "data", "flags");

    public static event Action<string>? FlagLoaded;

    private static readonly (string Keyword, string Code)[] CountryKeywords =
    {
        ("united kingdom", "GB"), ("great britain", "GB"), ("britain", "GB"), ("england", "GB"), ("london", "GB"),
        ("united states", "US"), ("usa", "US"), ("new york", "US"), ("los angeles", "US"), ("miami", "US"),
        ("new zealand", "NZ"), ("auckland", "NZ"),
        ("south africa", "ZA"), ("johannesburg", "ZA"),
        ("hong kong", "HK"),
        ("saudi", "SA"), ("riyadh", "SA"),
        ("germany", "DE"), ("frankfurt", "DE"), ("berlin", "DE"),
        ("poland", "PL"), ("warsaw", "PL"),
        ("italy", "IT"), ("milan", "IT"), ("rome", "IT"),
        ("france", "FR"), ("paris", "FR"),
        ("turkey", "TR"), ("türkiye", "TR"), ("istanbul", "TR"), ("ankara", "TR"),
        ("netherlands", "NL"), ("holland", "NL"), ("amsterdam", "NL"),
        ("finland", "FI"), ("helsinki", "FI"),
        ("sweden", "SE"), ("stockholm", "SE"),
        ("norway", "NO"), ("oslo", "NO"),
        ("denmark", "DK"), ("copenhagen", "DK"),
        ("switzerland", "CH"), ("zurich", "CH"),
        ("austria", "AT"), ("vienna", "AT"),
        ("czech", "CZ"), ("prague", "CZ"),
        ("spain", "ES"), ("madrid", "ES"),
        ("portugal", "PT"), ("lisbon", "PT"),
        ("greece", "GR"), ("athens", "GR"),
        ("belgium", "BE"), ("brussels", "BE"),
        ("ireland", "IE"), ("dublin", "IE"),
        ("romania", "RO"), ("bucharest", "RO"),
        ("bulgaria", "BG"), ("sofia", "BG"),
        ("hungary", "HU"), ("budapest", "HU"),
        ("estonia", "EE"), ("tallinn", "EE"),
        ("latvia", "LV"), ("riga", "LV"),
        ("lithuania", "LT"), ("vilnius", "LT"),
        ("ukraine", "UA"), ("kyiv", "UA"),
        ("russia", "RU"), ("moscow", "RU"),
        ("kazakhstan", "KZ"), ("almaty", "KZ"), ("astana", "KZ"),
        ("armenia", "AM"), ("yerevan", "AM"),
        ("luxembourg", "LU"),
        ("japan", "JP"), ("tokyo", "JP"),
        ("korea", "KR"), ("seoul", "KR"),
        ("singapore", "SG"),
        ("canada", "CA"), ("toronto", "CA"),
        ("australia", "AU"), ("sydney", "AU"),
        ("brazil", "BR"),
        ("israel", "IL"),
        ("uae", "AE"), ("dubai", "AE"), ("emirates", "AE"),
        ("angola", "AO"), ("luanda", "AO"),
        ("thailand", "TH"), ("bangkok", "TH"),
        ("vietnam", "VN"), ("hanoi", "VN"),
        ("indonesia", "ID"), ("jakarta", "ID"),
        ("india", "IN"), ("mumbai", "IN"),
        ("taiwan", "TW"), ("taipei", "TW"),
        ("malaysia", "MY"), ("kuala lumpur", "MY"),
        ("philippines", "PH"), ("manila", "PH"),
        ("argentina", "AR"), ("buenos aires", "AR"),
        ("mexico", "MX"),
        ("chile", "CL"), ("santiago", "CL"),
        ("colombia", "CO"), ("bogota", "CO"),
        ("egypt", "EG"), ("cairo", "EG"),
        ("serbia", "RS"), ("belgrade", "RS"),
        ("croatia", "HR"), ("zagreb", "HR"),
        ("slovakia", "SK"), ("bratislava", "SK"),
        ("slovenia", "SI"), ("ljubljana", "SI"),
        ("moldova", "MD"), ("chisinau", "MD"),
        ("georgia", "GE"), ("tbilisi", "GE"),
        ("azerbaijan", "AZ"), ("baku", "AZ"),
        ("belarus", "BY"), ("minsk", "BY"),
        ("uzbekistan", "UZ"), ("tashkent", "UZ"),
        ("cyprus", "CY"), ("nicosia", "CY"),
        ("iceland", "IS"), ("reykjavik", "IS")
    };

    public static string ExtractCountryCode(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "GL";
        }

        Rune? firstRi = null;
        foreach (Rune rune in rawName.EnumerateRunes())
        {
            if (rune.Value is >= 0x1F1E6 and <= 0x1F1FF)
            {
                if (firstRi == null)
                {
                    firstRi = rune;
                }
                else
                {
                    char c1 = (char)('A' + (firstRi.Value.Value - 0x1F1E6));
                    char c2 = (char)('A' + (rune.Value - 0x1F1E6));
                    string code = new(new[] { c1, c2 });
                    return code == "UK" ? "GB" : code;
                }
            }
            else
            {
                firstRi = null;
            }
        }

        string lower = rawName.ToLowerInvariant();
        foreach ((string keyword, string code) in CountryKeywords)
        {
            if (lower.Contains(keyword, StringComparison.Ordinal))
            {
                return code;
            }
        }

        return "GL";
    }

    public static string CleanNodeName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(rawName.Length);
        foreach (Rune rune in rawName.EnumerateRunes())
        {
            int v = rune.Value;
            if (v is >= 0x1F1E6 and <= 0x1F1FF ||
                v is >= 0x1F000 and <= 0x1FAFF ||
                v is 0xFE0E or 0xFE0F or 0x200D ||
                v is >= 0x2600 and <= 0x27BF)
            {
                continue;
            }

            sb.Append(rune.ToString());
        }

        return MultiSpaceRegex().Replace(sb.ToString(), " ").Trim();
    }

    public static ImageSource GetFlagIcon(string countryCode)
    {
        string normalized = string.IsNullOrWhiteSpace(countryCode)
            ? "GL"
            : countryCode.Trim().ToUpperInvariant();

        if (normalized == "UK")
        {
            normalized = "GB";
        }

        if (Cache.TryGetValue(normalized, out ImageSource? cached))
        {
            return cached;
        }

        if (IsValidIso2(normalized))
        {
            string diskPath = Path.Combine(FlagsCacheDir, $"{normalized.ToLowerInvariant()}.png");
            if (File.Exists(diskPath))
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(diskPath);
                    ImageSource? diskImg = LoadBitmapFromBytes(bytes);
                    if (diskImg != null)
                    {
                        Cache[normalized] = diskImg;
                        return diskImg;
                    }
                }
                catch
                {
                    // Fall back to GDI+ draw + re-download if cached file is corrupted.
                }
            }

            TriggerRemoteFetch(normalized);
        }

        ImageSource fallback = CreateFlagBitmapSource(normalized);
        Cache.TryAdd(normalized, fallback);
        return fallback;
    }

    private static bool IsValidIso2(string code) =>
        code.Length == 2 &&
        code != "GL" &&
        code[0] is >= 'A' and <= 'Z' &&
        code[1] is >= 'A' and <= 'Z';

    private static void TriggerRemoteFetch(string code)
    {
        if (!InFlight.TryAdd(code, 1))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                string lower = code.ToLowerInvariant();
                byte[] bytes = await FlagHttp.GetByteArrayAsync($"https://flagcdn.com/w80/{lower}.png");
                if (bytes.Length < 64)
                {
                    return;
                }

                ImageSource? loaded = LoadBitmapFromBytes(bytes);
                if (loaded == null)
                {
                    return;
                }

                Directory.CreateDirectory(FlagsCacheDir);
                await File.WriteAllBytesAsync(Path.Combine(FlagsCacheDir, $"{lower}.png"), bytes);

                Cache[code] = loaded;
                FlagLoaded?.Invoke(code);
            }
            catch
            {
                // Keep offline GDI+ flag when offline or blocked.
            }
            finally
            {
                InFlight.TryRemove(code, out _);
            }
        });
    }

    private static ImageSource? LoadBitmapFromBytes(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource CreateFlagBitmapSource(string code)
    {
        const int w = 36;
        const int h = 24;
        using var bmp = new Drawing.Bitmap(w, h);
        using (Drawing.Graphics g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            DrawFlag(g, code, w, h);
        }

        IntPtr hBitmap = bmp.GetHbitmap();
        try
        {
            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    private static void DrawFlag(Drawing.Graphics g, string code, int w, int h)
    {
        switch (code)
        {
            case "DE": DrawHorizontal3(g, w, h, "#111111", "#DD0000", "#FFCE00"); break;
            case "NL": DrawHorizontal3(g, w, h, "#AE1C28", "#FFFFFF", "#21468B"); break;
            case "RU": DrawHorizontal3(g, w, h, "#FFFFFF", "#0039A6", "#D52B1E"); break;
            case "HU": DrawHorizontal3(g, w, h, "#CD2A3E", "#FFFFFF", "#436F4D"); break;
            case "BG": DrawHorizontal3(g, w, h, "#FFFFFF", "#00966E", "#D62612"); break;
            case "EE": DrawHorizontal3(g, w, h, "#0072CE", "#111111", "#FFFFFF"); break;
            case "LT": DrawHorizontal3(g, w, h, "#FDB913", "#006A44", "#C1272D"); break;
            case "AT": DrawHorizontal3(g, w, h, "#ED2939", "#FFFFFF", "#ED2939"); break;
            case "LU": DrawHorizontal3(g, w, h, "#ED2939", "#FFFFFF", "#00A1DE"); break;
            case "AM": DrawHorizontal3(g, w, h, "#D90012", "#0033A0", "#F2A800"); break;
            case "IN":
                DrawHorizontal3(g, w, h, "#FF9933", "#FFFFFF", "#138808");
                FillCircle(g, "#000080", w * 0.50f, h * 0.50f, 3.0f);
                break;
            case "AR":
                DrawHorizontal3(g, w, h, "#74ACDF", "#FFFFFF", "#74ACDF");
                FillCircle(g, "#F6B40E", w * 0.50f, h * 0.50f, 2.8f);
                break;
            case "AZ":
                DrawHorizontal3(g, w, h, "#00B5E2", "#EF3340", "#509E2F");
                FillCircle(g, "#FFFFFF", w * 0.50f, h * 0.50f, 2.6f);
                break;
            case "RS": DrawHorizontal3(g, w, h, "#C6363C", "#0C4076", "#FFFFFF"); break;
            case "HR": DrawHorizontal3(g, w, h, "#FF0000", "#FFFFFF", "#171796"); break;
            case "SK": DrawHorizontal3(g, w, h, "#FFFFFF", "#0B4EA2", "#EE1C25"); break;
            case "SI": DrawHorizontal3(g, w, h, "#FFFFFF", "#005CE6", "#ED1C24"); break;
            case "EG":
                DrawHorizontal3(g, w, h, "#CE1126", "#FFFFFF", "#111111");
                FillCircle(g, "#C09300", w * 0.50f, h * 0.50f, 2.4f);
                break;
            case "UZ": DrawHorizontal3(g, w, h, "#1EB53A", "#FFFFFF", "#0099B5"); break;
            case "ES": DrawHorizontalBands(g, w, h, ("#AA151B", 0.25f), ("#F1BF00", 0.50f), ("#AA151B", 0.25f)); break;
            case "LV": DrawHorizontalBands(g, w, h, ("#9E3039", 0.40f), ("#FFFFFF", 0.20f), ("#9E3039", 0.40f)); break;
            case "TH":
                DrawHorizontalBands(g, w, h, ("#A51931", 1f / 6f), ("#F4F5F8", 1f / 6f), ("#2D2A4A", 2f / 6f), ("#F4F5F8", 1f / 6f), ("#A51931", 1f / 6f));
                break;
            case "CO": DrawHorizontalBands(g, w, h, ("#FCD116", 0.50f), ("#003893", 0.25f), ("#CE1126", 0.25f)); break;

            case "AO":
                DrawHorizontal2(g, w, h, "#CC092F", "#111111");
                FillCircle(g, "#FFCB00", w * 0.50f, h * 0.50f, 4.2f);
                break;

            case "FR": DrawVertical3(g, w, h, "#0055A4", "#FFFFFF", "#EF4135"); break;
            case "IT": DrawVertical3(g, w, h, "#009246", "#FFFFFF", "#CE2B37"); break;
            case "BE": DrawVertical3(g, w, h, "#111111", "#FAE042", "#ED2939"); break;
            case "IE": DrawVertical3(g, w, h, "#169B62", "#FFFFFF", "#FF883E"); break;
            case "RO": DrawVertical3(g, w, h, "#002B7F", "#FCD116", "#CE1126"); break;
            case "MD": DrawVertical3(g, w, h, "#0046AE", "#FFD200", "#CC092F"); break;
            case "MX":
                DrawVertical3(g, w, h, "#006847", "#FFFFFF", "#CE1126");
                FillCircle(g, "#6B4F2B", w * 0.50f, h * 0.50f, 3.0f);
                break;
            case "CA":
                DrawVerticalBands(g, w, h, ("#D80621", 0.25f), ("#FFFFFF", 0.50f), ("#D80621", 0.25f));
                FillRect(g, "#D80621", w * 0.40f, h * 0.25f, w * 0.20f, h * 0.50f);
                break;

            case "PL": DrawHorizontal2(g, w, h, "#FFFFFF", "#DC143C"); break;
            case "UA": DrawHorizontal2(g, w, h, "#0057B7", "#FFD700"); break;
            case "ID": DrawHorizontal2(g, w, h, "#CE1126", "#FFFFFF"); break;
            case "SG":
                DrawHorizontal2(g, w, h, "#EF3340", "#FFFFFF");
                FillCircle(g, "#FFFFFF", w * 0.22f, h * 0.25f, 4.2f);
                FillCircle(g, "#EF3340", w * 0.26f, h * 0.25f, 3.6f);
                break;

            case "BY":
                DrawHorizontalBands(g, w, h, ("#D22730", 2f / 3f), ("#009739", 1f / 3f));
                FillRect(g, "#FFFFFF", 0, 0, w * 0.14f, h);
                break;

            case "VN":
                FillRect(g, "#DA251D", 0, 0, w, h);
                FillCircle(g, "#FFFF00", w * 0.50f, h * 0.50f, 5.2f);
                break;

            case "TW":
                FillRect(g, "#FE0000", 0, 0, w, h);
                FillRect(g, "#000095", 0, 0, w * 0.50f, h * 0.50f);
                FillCircle(g, "#FFFFFF", w * 0.25f, h * 0.25f, 3.8f);
                break;

            case "PH":
                DrawHorizontal2(g, w, h, "#0038A8", "#CE1126");
                using (var triBrush = BrushFromHex("#FFFFFF"))
                {
                    g.FillPolygon(triBrush, new[]
                    {
                        new Drawing.PointF(0, 0),
                        new Drawing.PointF(w * 0.46f, h * 0.5f),
                        new Drawing.PointF(0, h)
                    });
                }
                FillCircle(g, "#FCD116", w * 0.16f, h * 0.50f, 3.0f);
                break;

            case "CL":
                DrawHorizontal2(g, w, h, "#FFFFFF", "#D52B1E");
                FillRect(g, "#0039A6", 0, 0, w * 0.42f, h * 0.50f);
                FillCircle(g, "#FFFFFF", w * 0.21f, h * 0.25f, 3.0f);
                break;

            case "MY":
                for (int i = 0; i < 7; i++)
                {
                    FillRect(g, i % 2 == 0 ? "#CC0001" : "#FFFFFF", 0, i * (h / 7f), w, h / 7f + 0.5f);
                }
                FillRect(g, "#010066", 0, 0, w * 0.46f, h * (4f / 7f));
                FillCircle(g, "#FFCC00", w * 0.23f, h * 0.28f, 3.6f);
                break;

            case "CZ":
                DrawHorizontal2(g, w, h, "#FFFFFF", "#D7141A");
                using (var triBrush = BrushFromHex("#11457E"))
                {
                    g.FillPolygon(triBrush, new[]
                    {
                        new Drawing.PointF(0, 0),
                        new Drawing.PointF(w * 0.48f, h * 0.5f),
                        new Drawing.PointF(0, h)
                    });
                }
                break;

            case "FI": DrawNordicCross(g, w, h, "#FFFFFF", "#003580"); break;
            case "SE": DrawNordicCross(g, w, h, "#006AA7", "#FECC00"); break;
            case "DK": DrawNordicCross(g, w, h, "#C60C30", "#FFFFFF"); break;
            case "NO":
                DrawNordicCross(g, w, h, "#BA0C2F", "#FFFFFF");
                FillRect(g, "#00205B", w * 0.30f, 0, w * 0.11f, h);
                FillRect(g, "#00205B", 0, h * 0.41f, w, h * 0.18f);
                break;
            case "IS":
                DrawNordicCross(g, w, h, "#02529C", "#FFFFFF");
                FillRect(g, "#DC1E35", w * 0.30f, 0, w * 0.11f, h);
                FillRect(g, "#DC1E35", 0, h * 0.41f, w, h * 0.18f);
                break;
            case "GE":
                FillRect(g, "#FFFFFF", 0, 0, w, h);
                FillRect(g, "#FF0000", w * 0.43f, 0, w * 0.14f, h);
                FillRect(g, "#FF0000", 0, h * 0.40f, w, h * 0.20f);
                break;

            case "CH":
                FillRect(g, "#D52B1E", 0, 0, w, h);
                FillRect(g, "#FFFFFF", w * 0.43f, h * 0.20f, w * 0.14f, h * 0.60f);
                FillRect(g, "#FFFFFF", w * 0.30f, h * 0.39f, w * 0.40f, h * 0.22f);
                break;

            case "TR":
                FillRect(g, "#E30A17", 0, 0, w, h);
                FillCircle(g, "#FFFFFF", w * 0.36f, h * 0.50f, 6.2f);
                FillCircle(g, "#E30A17", w * 0.42f, h * 0.50f, 5.0f);
                FillCircle(g, "#FFFFFF", w * 0.59f, h * 0.50f, 2.2f);
                break;

            case "JP":
                FillRect(g, "#FFFFFF", 0, 0, w, h);
                FillCircle(g, "#BC002D", w * 0.50f, h * 0.50f, 6.4f);
                break;

            case "KZ":
                FillRect(g, "#00AFCA", 0, 0, w, h);
                FillCircle(g, "#FEC50C", w * 0.50f, h * 0.46f, 5.2f);
                break;

            case "AE":
                DrawHorizontal3(g, w, h, "#00732F", "#FFFFFF", "#111111");
                FillRect(g, "#FF0000", 0, 0, w * 0.26f, h);
                break;

            case "SA":
                FillRect(g, "#006C35", 0, 0, w, h);
                FillRect(g, "#FFFFFF", w * 0.24f, h * 0.64f, w * 0.52f, h * 0.10f);
                break;

            case "CY":
                FillRect(g, "#FFFFFF", 0, 0, w, h);
                FillCircle(g, "#D57800", w * 0.50f, h * 0.46f, 5.0f);
                break;

            case "ZA":
                DrawHorizontal2(g, w, h, "#E03C31", "#001489");
                FillRect(g, "#007749", 0, h * 0.34f, w, h * 0.32f);
                using (var triBrush = BrushFromHex("#111111"))
                {
                    g.FillPolygon(triBrush, new[]
                    {
                        new Drawing.PointF(0, 0),
                        new Drawing.PointF(w * 0.40f, h * 0.5f),
                        new Drawing.PointF(0, h)
                    });
                }
                break;

            case "GB":
                FillRect(g, "#012169", 0, 0, w, h);
                DrawLine(g, "#FFFFFF", 4.5f, 0, 0, w, h);
                DrawLine(g, "#FFFFFF", 4.5f, w, 0, 0, h);
                DrawLine(g, "#C8102E", 2.2f, 0, 0, w, h);
                DrawLine(g, "#C8102E", 2.2f, w, 0, 0, h);
                FillRect(g, "#FFFFFF", w * 0.40f, 0, w * 0.20f, h);
                FillRect(g, "#FFFFFF", 0, h * 0.35f, w, h * 0.30f);
                FillRect(g, "#C8102E", w * 0.44f, 0, w * 0.12f, h);
                FillRect(g, "#C8102E", 0, h * 0.41f, w, h * 0.18f);
                break;

            case "US":
                for (int i = 0; i < 7; i++)
                {
                    FillRect(g, i % 2 == 0 ? "#B22234" : "#FFFFFF", 0, i * (h / 7f), w, h / 7f + 0.5f);
                }
                FillRect(g, "#3C3B6E", 0, 0, w * 0.44f, h * (4f / 7f));
                break;

            case "HK":
                FillRect(g, "#DE2910", 0, 0, w, h);
                FillCircle(g, "#FFFFFF", w * 0.50f, h * 0.50f, 5.0f);
                break;

            case "KR":
                FillRect(g, "#FFFFFF", 0, 0, w, h);
                FillCircle(g, "#CD2E3A", w * 0.50f, h * 0.46f, 5.0f);
                FillCircle(g, "#0047A0", w * 0.50f, h * 0.56f, 4.6f);
                break;

            case "IL":
                FillRect(g, "#FFFFFF", 0, 0, w, h);
                FillRect(g, "#0038B8", 0, h * 0.14f, w, h * 0.16f);
                FillRect(g, "#0038B8", 0, h * 0.70f, w, h * 0.16f);
                FillCircle(g, "#0038B8", w * 0.50f, h * 0.50f, 3.4f);
                break;

            case "BR":
                FillRect(g, "#009C3B", 0, 0, w, h);
                using (var diamond = BrushFromHex("#FFDF00"))
                {
                    g.FillPolygon(diamond, new[]
                    {
                        new Drawing.PointF(w * 0.5f, h * 0.14f),
                        new Drawing.PointF(w * 0.86f, h * 0.5f),
                        new Drawing.PointF(w * 0.5f, h * 0.86f),
                        new Drawing.PointF(w * 0.14f, h * 0.5f)
                    });
                }
                FillCircle(g, "#002776", w * 0.50f, h * 0.50f, 4.4f);
                break;

            case "GR":
                for (int i = 0; i < 5; i++)
                {
                    FillRect(g, i % 2 == 0 ? "#0D5EAF" : "#FFFFFF", 0, i * (h / 5f), w, h / 5f + 0.5f);
                }
                FillRect(g, "#0D5EAF", 0, 0, w * 0.42f, h * 0.60f);
                FillRect(g, "#FFFFFF", w * 0.17f, 0, w * 0.08f, h * 0.60f);
                FillRect(g, "#FFFFFF", 0, h * 0.24f, w * 0.42f, h * 0.12f);
                break;

            case "PT":
                DrawVerticalBands(g, w, h, ("#006600", 0.40f), ("#FF0000", 0.60f));
                FillCircle(g, "#FFCC00", w * 0.40f, h * 0.50f, 4.5f);
                break;

            case "AU":
            case "NZ":
                FillRect(g, "#012169", 0, 0, w, h);
                FillRect(g, "#FFFFFF", w * 0.18f, 0, w * 0.08f, h * 0.50f);
                FillRect(g, "#FFFFFF", 0, h * 0.20f, w * 0.44f, h * 0.10f);
                FillRect(g, "#C8102E", w * 0.20f, 0, w * 0.04f, h * 0.50f);
                FillRect(g, "#C8102E", 0, h * 0.22f, w * 0.44f, h * 0.06f);
                FillCircle(g, code == "NZ" ? "#CC142B" : "#FFFFFF", w * 0.72f, h * 0.35f, 1.8f);
                FillCircle(g, code == "NZ" ? "#CC142B" : "#FFFFFF", w * 0.78f, h * 0.65f, 1.8f);
                break;

            default:
                FillRect(g, "#1A222D", 0, 0, w, h);
                using (var font = new Drawing.Font("Segoe UI", 8.5f, Drawing.FontStyle.Bold))
                using (var textBrush = BrushFromHex("#CBD5E1"))
                using (var sf = new Drawing.StringFormat
                {
                    Alignment = Drawing.StringAlignment.Center,
                    LineAlignment = Drawing.StringAlignment.Center
                })
                {
                    g.DrawString(code, font, textBrush, new Drawing.RectangleF(0, 0, w, h), sf);
                }
                break;
        }
    }

    private static void DrawHorizontal2(Drawing.Graphics g, int w, int h, string topHex, string bottomHex)
    {
        FillRect(g, topHex, 0, 0, w, h / 2f);
        FillRect(g, bottomHex, 0, h / 2f, w, h / 2f);
    }

    private static void DrawHorizontal3(Drawing.Graphics g, int w, int h, string c1, string c2, string c3) =>
        DrawHorizontalBands(g, w, h, (c1, 1f / 3f), (c2, 1f / 3f), (c3, 1f / 3f));

    private static void DrawHorizontalBands(Drawing.Graphics g, int w, int h, params (string Hex, float Ratio)[] bands)
    {
        float y = 0;
        foreach ((string hex, float ratio) in bands)
        {
            float bh = h * ratio;
            FillRect(g, hex, 0, y, w, bh + 0.5f);
            y += bh;
        }
    }

    private static void DrawVertical3(Drawing.Graphics g, int w, int h, string c1, string c2, string c3) =>
        DrawVerticalBands(g, w, h, (c1, 1f / 3f), (c2, 1f / 3f), (c3, 1f / 3f));

    private static void DrawVerticalBands(Drawing.Graphics g, int w, int h, params (string Hex, float Ratio)[] bands)
    {
        float x = 0;
        foreach ((string hex, float ratio) in bands)
        {
            float bw = w * ratio;
            FillRect(g, hex, x, 0, bw + 0.5f, h);
            x += bw;
        }
    }

    private static void DrawNordicCross(Drawing.Graphics g, int w, int h, string bgHex, string crossHex)
    {
        FillRect(g, bgHex, 0, 0, w, h);
        FillRect(g, crossHex, w * 0.27f, 0, w * 0.17f, h);
        FillRect(g, crossHex, 0, h * 0.36f, w, h * 0.28f);
    }

    private static void FillRect(Drawing.Graphics g, string hex, float x, float y, float w, float h)
    {
        using Drawing.SolidBrush brush = BrushFromHex(hex);
        g.FillRectangle(brush, x, y, w, h);
    }

    private static void FillCircle(Drawing.Graphics g, string hex, float cx, float cy, float r)
    {
        using Drawing.SolidBrush brush = BrushFromHex(hex);
        g.FillEllipse(brush, cx - r, cy - r, r * 2, r * 2);
    }

    private static void DrawLine(Drawing.Graphics g, string hex, float width, float x1, float y1, float x2, float y2)
    {
        using var pen = new Drawing.Pen(Drawing.ColorTranslator.FromHtml(hex), width);
        g.DrawLine(pen, x1, y1, x2, y2);
    }

    private static Drawing.SolidBrush BrushFromHex(string hex) =>
        new(Drawing.ColorTranslator.FromHtml(hex));

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
