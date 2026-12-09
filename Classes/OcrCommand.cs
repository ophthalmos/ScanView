namespace ScanView.Classes;

/// <summary>Texterkennung über die Kommandozeile – für andere Programme, zuerst PDFlight (seit 08.12.2026, Wunsch des Autors: PDFlight
/// stellt die Seiten mit PDFium als Bilder dar, ScanView erkennt sie mit Tesseract). Läuft ohne Fenster und neben einer offenen
/// ScanView-Instanz (Program.Main wertet „ocr“ vor der Einmal-Sperre aus).
/// <code>
/// ScanView.exe ocr [--lang deu+eng] [--text-only] --out &lt;Ziel.pdf&gt; &lt;Bild1&gt; [&lt;Bild2&gt; …]
/// ScanView.exe ocr --list-langs
/// ScanView.exe ocr --default-lang
/// </code>
/// Bilder: alles, was Leptonica lesen kann (PNG, TIFF, JPEG …), je Bild eine Seite in dieser Reihenfolge; die Auflösung kommt aus der
/// Datei (sonst 300 dpi). Ohne <c>--lang</c> gilt die in ScanView eingestellte Sprache. <c>--text-only</c>: nur die unsichtbare
/// Textschicht ohne Bild. Ausgaben für das aufrufende Programm (keine Benutzertexte – wie beim TWAIN-Helfer übersetzt der Aufrufer die
/// Exit-Codes): stdout je fertige Seite „page n/m“, bei <c>--list-langs</c> je Zeile ein Sprachcode, bei <c>--default-lang</c> eine Zeile mit der eingestellten Sprache (z. B. „deu+eng“; seit
/// 09.12.2026 – PDFlight nennt sie in seiner Rückfrage); stderr eine Zeile Fehlerbeschreibung.
/// Abbrechen = Prozess beenden; eine halbe Ausgabedatei bleibt dann nicht liegen, weil sie erst am Ende geschrieben wird.</summary>
internal static class OcrCommand
{
    public const int ExitOk = 0;
    public const int ExitUsage = 1;            // falscher Aufruf, Bild fehlt
    public const int ExitLanguageMissing = 2;  // Sprachdaten fehlen in tessdata
    public const int ExitFailed = 3;           // Erkennung oder Schreiben gescheitert

    public static int Run(string[] args)
    {
        string? language = null, output = null;
        var textOnly = false;
        var listLanguages = false;
        var defaultLanguage = false;
        List<string> images = [];
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--lang" when i + 1 < args.Length: language = args[++i]; break;
                case "--out" when i + 1 < args.Length: output = args[++i]; break;
                case "--text-only": textOnly = true; break;
                case "--list-langs": listLanguages = true; break;
                case "--default-lang": defaultLanguage = true; break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal)) { return Fail(ExitUsage, "unknown or incomplete option: " + args[i]); }
                    images.Add(args[i]);
                    break;
            }
        }
        if (listLanguages)
        {
            foreach (var code in OcrLanguages.Installed()) { Console.Out.WriteLine(code); }
            Console.Out.Flush();
            return ExitOk;
        }
        if (defaultLanguage)
        {
            Console.Out.WriteLine(AppSettings.Load().OcrLanguage);
            Console.Out.Flush();
            return ExitOk;
        }
        if (string.IsNullOrWhiteSpace(output)) { return Fail(ExitUsage, "missing --out <file.pdf>"); }
        if (images.Count == 0) { return Fail(ExitUsage, "no images given"); }
        if (images.FirstOrDefault(image => !File.Exists(image)) is { } missingImage) { return Fail(ExitUsage, "image not found: " + missingImage); }
        language = string.IsNullOrWhiteSpace(language) ? AppSettings.Load().OcrLanguage : language.Trim();
        var tessData = Path.Combine(AppContext.BaseDirectory, "tessdata");
        if (language.Split('+').FirstOrDefault(code => code.Length == 0 || !File.Exists(Path.Combine(tessData, code + ".traineddata"))) is { } missingLanguage)
        {
            return Fail(ExitLanguageMissing, "language data missing: " + (missingLanguage.Length == 0 ? language : missingLanguage));
        }
        try
        {
            OcrPdfService.CreateSearchablePdf(images, output, language, 75, Progress, meta: null, textOnly: textOnly);
            return ExitOk;
        }
        catch (Exception ex) // Kommandozeile: jeder Fehler wird zum Exit-Code, nichts bleibt als Absturzdialog stehen
        {
            try { if (File.Exists(output)) { File.Delete(output); } } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return Fail(ExitFailed, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static readonly Lock ConsoleLock = new(); // die Seiten werden parallel erkannt
    private static int reported;

    /// <summary>„page n/m“ nur aufsteigend – parallel fertige Seiten melden sich sonst gelegentlich in vertauschter Reihenfolge.</summary>
    private static void Progress(int done, int total)
    {
        lock (ConsoleLock)
        {
            if (done <= reported) { return; }
            reported = done;
            Console.Out.WriteLine($"page {done}/{total}");
            Console.Out.Flush();
        }
    }

    private static int Fail(int code, string message)
    {
        Console.Error.WriteLine(message.ReplaceLineEndings(" "));
        Console.Error.Flush();
        return code;
    }
}
