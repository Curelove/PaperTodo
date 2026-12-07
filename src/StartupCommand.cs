namespace PaperTodo;

public enum StartupCommandKind
{
    None,
    Show,
    Hide,
    Toggle,
    NewTodo,
    NewNote,
    Settings,
    SettingsVisual,
    Exit
}

public sealed class StartupCommand
{
    private static readonly string[] DefaultLanguageOptionNames =
    [
        "language",
        "lang",
        "default-language"
    ];

    private static readonly string[] IsolatedDataDirOptionNames =
    [
        "isolated-data-dir",
        "data-dir"
    ];

    public StartupCommand(
        StartupCommandKind kind,
        string? defaultLanguage = null,
        string? isolatedDataDirectory = null)
    {
        Kind = kind;
        DefaultLanguage = defaultLanguage;
        IsolatedDataDirectory = isolatedDataDirectory;
    }

    public StartupCommandKind Kind { get; }
    public string? DefaultLanguage { get; }
    public string? IsolatedDataDirectory { get; }

    public bool CreatesPaper => Kind is StartupCommandKind.NewTodo or StartupCommandKind.NewNote;

    public static StartupCommand Parse(
        IReadOnlyList<string> args,
        StartupCommandKind defaultWhenEmpty = StartupCommandKind.None)
    {
        var kind = defaultWhenEmpty;
        var hasMeaningfulArgument = false;
        var hasCommandCandidate = false;
        string? defaultLanguage = null;
        string? isolatedDataDirectory = null;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = (args[index] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(argument))
            {
                continue;
            }

            hasMeaningfulArgument = true;
            if (TryParseNamedOption(argument, DefaultLanguageOptionNames, out var inlineLanguage, out var needsSeparateValue))
            {
                if (!string.IsNullOrWhiteSpace(inlineLanguage))
                {
                    defaultLanguage = inlineLanguage.Trim();
                }
                else if (needsSeparateValue &&
                    index + 1 < args.Count &&
                    IsSeparateOptionValue(args[index + 1]))
                {
                    defaultLanguage = args[++index].Trim();
                }

                continue;
            }

            if (TryParseNamedOption(argument, IsolatedDataDirOptionNames, out var inlineDataDir, out var needsSeparateDataDir))
            {
                if (!string.IsNullOrWhiteSpace(inlineDataDir))
                {
                    isolatedDataDirectory = inlineDataDir.Trim();
                }
                else if (needsSeparateDataDir &&
                    index + 1 < args.Count &&
                    IsSeparateOptionValue(args[index + 1]))
                {
                    isolatedDataDirectory = args[++index].Trim();
                }

                continue;
            }

            if (!hasCommandCandidate)
            {
                kind = ParseKind(Normalize(argument));
                hasCommandCandidate = true;
            }
        }

        // A language-only or data-dir-only invocation is meaningful but is not a window command.
        // Forwarding it to an already-running instance must not fall through to Show.
        if (!hasCommandCandidate && hasMeaningfulArgument)
        {
            kind = StartupCommandKind.None;
        }

        return new StartupCommand(kind, defaultLanguage, isolatedDataDirectory);
    }

    private static StartupCommandKind ParseKind(string command)
    {
        return command switch
        {
            "show" or "open" => StartupCommandKind.Show,
            "hide" => StartupCommandKind.Hide,
            "toggle" => StartupCommandKind.Toggle,
            "new-todo" or "todo" => StartupCommandKind.NewTodo,
            "new-note" or "note" or "paper" => StartupCommandKind.NewNote,
            "settings" => StartupCommandKind.Settings,
            "settings-visual" => StartupCommandKind.SettingsVisual,
            "exit" or "quit" => StartupCommandKind.Exit,
            _ => StartupCommandKind.None
        };
    }

    private static bool TryParseNamedOption(
        string argument,
        string[] optionNames,
        out string? inlineValue,
        out bool needsSeparateValue)
    {
        var option = argument.Trim().TrimStart('-', '/');
        foreach (var name in optionNames)
        {
            if (string.Equals(option, name, StringComparison.OrdinalIgnoreCase))
            {
                inlineValue = null;
                needsSeparateValue = true;
                return true;
            }

            foreach (var separator in new[] { '=', ':' })
            {
                var prefix = name + separator;
                if (option.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    inlineValue = option[prefix.Length..];
                    needsSeparateValue = false;
                    return true;
                }
            }
        }

        inlineValue = null;
        needsSeparateValue = false;
        return false;
    }

    private static bool IsSeparateOptionValue(string? argument)
    {
        var value = (argument ?? "").Trim();
        return !string.IsNullOrWhiteSpace(value) &&
            !value.StartsWith("-", StringComparison.Ordinal) &&
            !value.StartsWith("/", StringComparison.Ordinal);
    }

    private static string Normalize(string arg)
    {
        return arg.Trim().TrimStart('-', '/').ToLowerInvariant();
    }
}
