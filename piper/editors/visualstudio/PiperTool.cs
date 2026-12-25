using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Piper.VisualStudio;

/// <summary>The installed <c>piper</c> tool, and which files make up a program, as its language server decides.</summary>
internal static class PiperTool
{
    public const string NotFound =
        "The piper command wasn't found. Install it with 'dotnet tool install -g PiperLang', then restart Visual Studio.";

    /// <summary>
    /// The installed tool: on the PATH, or in the folder .NET puts global tools in, which a Visual Studio that was open
    /// when the first tool was installed doesn't have on its PATH. Null if it's in neither.
    /// </summary>
    public static string? Find() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split([Path.PathSeparator], StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools"))
            .Where(folder => folder.IndexOfAny(Path.GetInvalidPathChars()) < 0)
            .Select(folder => Path.Combine(folder.Trim(), "piper.exe"))
            .FirstOrDefault(File.Exists);

    /// <summary>
    /// What to give <c>piper run</c> for <paramref name="file"/>: the nearest folder above it with a piper.json, or a
    /// .csproj using PiperLang.Build; or the file, if it's a program on its own.
    /// </summary>
    public static string ProgramOf(string file)
    {
        for (var folder = Directory.GetParent(file); folder is not null; folder = folder.Parent)
        {
            try
            {
                if (File.Exists(Path.Combine(folder.FullName, "piper.json")) ||
                    folder.EnumerateFiles("*.csproj").Any(p => Regex.IsMatch(File.ReadAllText(p.FullName), @"Piper(Lang)?\.Build", RegexOptions.IgnoreCase)))
                    return folder.FullName;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // An unreadable folder: keep looking above it.
            }
        }
        return file;
    }

    /// <summary>A command line of these arguments, each quoted. A quote can't be in a path, but a backslash can end one.</summary>
    public static string Arguments(IEnumerable<string> arguments) =>
        string.Join(" ", arguments.Select(a => $"\"{a}{(a.EndsWith("\\", StringComparison.Ordinal) ? "\\" : "")}\""));
}
