namespace OsuBeatmapSync.Utils;

public static class ConsoleUi
{
    public static void Header(string title)
    {
        Console.WriteLine();
        WriteColored("==========================================================", ConsoleColor.DarkCyan);
        WriteColored($"  {title}", ConsoleColor.Cyan);
        WriteColored("==========================================================", ConsoleColor.DarkCyan);
    }

    public static void Section(string title)
    {
        Console.WriteLine();
        WriteColored($"=== {title} ===", ConsoleColor.Cyan);
    }

    public static void Info(string message) => Console.WriteLine(message);

    public static void Success(string message) => WriteColored(message, ConsoleColor.Green);

    public static void Warn(string message) => WriteColored(message, ConsoleColor.Yellow);

    public static void Error(string message) => WriteColored(message, ConsoleColor.Red);

    public static void WriteColored(string message, ConsoleColor color)
    {
        var prev = Console.ForegroundColor;
        try
        {
            Console.ForegroundColor = color;
            Console.WriteLine(message);
        }
        finally
        {
            Console.ForegroundColor = prev;
        }
    }

    public static string Prompt(string label, string? defaultValue = null)
    {
        if (!string.IsNullOrEmpty(defaultValue))
        {
            Console.Write($"{label} [{defaultValue}]: ");
        }
        else
        {
            Console.Write($"{label}: ");
        }

        var input = Console.ReadLine()?.Trim();
        return string.IsNullOrEmpty(input) ? (defaultValue ?? "") : input;
    }

    public static bool PromptYesNo(string question, bool defaultYes = true)
    {
        var suffix = defaultYes ? "[Y/n]" : "[y/N]";
        Console.Write($"{question} {suffix}: ");
        var input = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(input))
        {
            return defaultYes;
        }

        return input is "y" or "yes" or "はい";
    }

    public static void PauseIfInteractive(bool isInteractive)
    {
        if (!isInteractive || Console.IsInputRedirected)
        {
            return;
        }

        Console.WriteLine();
        Console.Write(Loc.T("Press Enter to continue...", "Enterキーを押して続行..."));
        Console.ReadLine();
    }
}
