using System.Collections;

namespace Waymark.Modules.Commands.Execution;

/// <summary>
/// The environment of a command. Waymark's own variables are not passed on: only a short list that programs need to work is kept,
/// so keys and settings in Waymark's environment never reach a build, a test or a script. Prompts are switched off because nobody can answer them.
/// </summary>
public static class ChildEnvironment
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "TEMP", "TMP", "TMPDIR", "USERPROFILE", "HOME", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)",
        "CommonProgramW6432", "USERNAME", "USERDOMAIN", "COMPUTERNAME", "OS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL",
        "PROCESSOR_REVISION", "NUMBER_OF_PROCESSORS", "LANG", "LC_ALL", "USER", "LOGNAME", "SHELL", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "SSH_AUTH_SOCK", "JAVA_HOME", "ANDROID_HOME", "ANDROID_SDK_ROOT", "GRADLE_USER_HOME",

        // macOS: without LC_CTYPE or __CF_USER_TEXT_ENCODING, Python, git and the system tools can fall back to ASCII; the rest are where
        // Homebrew, nvm, pyenv and Xcode keep their tools.
        "LC_CTYPE", "__CF_USER_TEXT_ENCODING", "TERM", "HOMEBREW_PREFIX", "HOMEBREW_CELLAR", "HOMEBREW_REPOSITORY", "NVM_DIR", "NVM_BIN",
        "PYENV_ROOT", "DEVELOPER_DIR", "SDKROOT",
    };

    private static readonly string[] AllowedPrefixes = ["NUGET_", "DOTNET_", "UV_", "PIP_"];

    // These describe how Waymark itself was started and would change the behaviour of the program being run. The JVM ones can load an agent or
    // change the class path of every Java process a build starts; they stay out even if a later change widens the allowed list, because Denied is
    // tested first.
    private static readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase)
    {
        "DOTNET_ENVIRONMENT", "DOTNET_URLS", "DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "DOTNET_WATCH", "DOTNET_USE_POLLING_FILE_WATCHER",
        "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS", "JAVA_OPTS", "MAVEN_OPTS", "MAVEN_ARGS", "GRADLE_OPTS", "CLASSPATH",
    };

    private static readonly Dictionary<string, string> Forced = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DOTNET_NOLOGO"] = "1",
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
        ["DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION"] = "1",
        ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never",
        ["GIT_EDITOR"] = "true",
        ["GIT_PAGER"] = "cat",
        ["PAGER"] = "cat",
        ["FORCE_COLOR"] = "1",
        ["CLICOLOR_FORCE"] = "1",
        ["PYTHONUNBUFFERED"] = "1",
        ["PYTHONIOENCODING"] = "utf-8",
        ["PYTHONDONTWRITEBYTECODE"] = "1",
        ["PIP_NO_INPUT"] = "1",
        ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1",
        ["PIP_REQUIRE_VIRTUALENV"] = "1",
        ["UV_NO_PROGRESS"] = "1",
        ["CI"] = "1",
        ["NO_UPDATE_NOTIFIER"] = "1",
        ["npm_config_update_notifier"] = "false",
        ["npm_config_fund"] = "false",
    };

    // A program in a terminal keeps running and can be answered, so it is not told it runs on a build server: watchers, dev-server comforts and
    // interactive answers stay on. A watcher restarts on edits it cannot apply instead of asking, and nothing opens a browser on the owner's screen.
    private static readonly Dictionary<string, string> TerminalForced = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DOTNET_WATCH_RESTART_ON_RUDE_EDIT"] = "1",
        ["DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER"] = "1",
        ["BROWSER"] = "none",
        ["PY_COLORS"] = "1",
    };

    /// <summary>The environment of a program that keeps running in a terminal: the same as <see cref="Build"/> without CI=1, plus the terminal settings.</summary>
    public static Dictionary<string, string> BuildForTerminal(IReadOnlyDictionary<string, string>? extra = null)
    {
        var result = Build();
        result.Remove("CI");
        foreach (var (key, value) in TerminalForced)
        {
            result[key] = value;
        }

        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                result[key] = value;
            }
        }

        return result;
    }

    public static Dictionary<string, string> Build(IReadOnlyDictionary<string, string>? extra = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string name || entry.Value is not string value)
            {
                continue;
            }

            if (Denied.Contains(name))
            {
                continue;
            }

            if (Allowed.Contains(name) || AllowedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                result[name] = value;
            }
        }

        foreach (var (key, value) in Forced)
        {
            result[key] = value;
        }

        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                result[key] = value;
            }
        }

        return result;
    }
}
