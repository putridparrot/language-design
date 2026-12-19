using System.Text.Json;
using System.Text.Json.Serialization;

namespace Piper;

/// <summary>
/// The failing cases a program's tests have found, kept in a file beside it (<c>piper.failures.json</c>, committed) so
/// every later run tries them first: a property test's smallest failing case, as the choices its values were made from
/// (see Piper.Runtime's <c>PiperChoices</c>), and a simulated test's failing seed. A case stays once it passes again, as
/// a check that its bug stays fixed; <see cref="Prune"/> removes those whose test is gone or has changed shape.
/// </summary>
public sealed class PiperFailures
{
    /// <summary>The file's name in a program's folder, beside its piper.json.</summary>
    public const string FileName = "piper.failures.json";

    /// <summary>One saved case: a property test's (<see cref="Size"/> and <see cref="Choices"/>) or a simulated test's (<see cref="Seed"/>).</summary>
    /// <param name="Shape">The test's parameters, <c>xs: List&lt;int&gt;</c>, or <c>simulate</c>: a case is tried only by a test of the same shape.</param>
    /// <param name="Choices">The choices, as numbers separated by spaces, so the file stays short and diffs read well.</param>
    /// <param name="Values">The values, as a failure showed them: for a person reading the file; replaying doesn't read it.</param>
    public sealed record Entry(
        string Shape,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Size = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Choices = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Seed = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Values = null)
    {
        internal IReadOnlyList<ulong> ChoiceList =>
            [.. (Choices ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ulong.Parse)];
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SortedDictionary<string, List<Entry>> _tests;
    private readonly HashSet<(string Test, string Shape)> _known = [];

    private PiperFailures(string path, SortedDictionary<string, List<Entry>> tests)
    {
        FilePath = path;
        _tests = tests;
    }

    public string FilePath { get; }

    /// <summary>Cases added this run, which <see cref="Write"/> saves.</summary>
    public int Added { get; private set; }

    /// <summary>Whether there's anything to write: cases added, or pruned.</summary>
    public bool Changed { get; private set; }

    /// <summary>The saved cases at <paramref name="path"/>, or none if there's no file yet.</summary>
    /// <exception cref="InvalidDataException">The file isn't a failures file Piper can read.</exception>
    public static PiperFailures Load(string path)
    {
        var tests = new SortedDictionary<string, List<Entry>>(StringComparer.Ordinal);
        if (File.Exists(path))
        {
            try
            {
                var read = JsonSerializer.Deserialize<Dictionary<string, List<Entry>>>(File.ReadAllText(path), Json) ?? [];
                foreach (var (test, entries) in read)
                    tests[test] = [.. entries.Where(e => e is not null)];
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
            {
                throw new InvalidDataException($"{path} isn't a failures file Piper can read: {ex.Message}", ex);
            }
        }
        return new PiperFailures(path, tests);
    }

    /// <summary>The saved cases of a test, of its shape: those of another shape are skipped, as their choices would make other values.</summary>
    public IReadOnlyList<Entry> For(string test, string shape)
    {
        _known.Add((test, shape));
        return _tests.TryGetValue(test, out var entries) ? [.. entries.Where(e => e.Shape == shape)] : [];
    }

    /// <summary>Saves a new failing case of a test (one it has already is left as it is).</summary>
    public void Add(string test, Entry entry)
    {
        if (!_tests.TryGetValue(test, out var entries))
            _tests[test] = entries = [];
        if (entries.Any(e => e.Shape == entry.Shape && e.Choices == entry.Choices && e.Seed == entry.Seed))
            return;
        entries.Add(entry);
        Added++;
        Changed = true;
    }

    /// <summary>A test the program has, and its shape, so <see cref="Prune"/> keeps its cases.</summary>
    public void Known(string test, string shape) => _known.Add((test, shape));

    /// <summary>Removes the cases no test can replay: their test is gone, or its shape changed. How many it removed.</summary>
    public int Prune()
    {
        var removed = 0;
        foreach (var test in _tests.Keys.ToList())
        {
            removed += _tests[test].RemoveAll(e => !_known.Contains((test, e.Shape)));
            if (_tests[test].Count == 0)
                _tests.Remove(test);
        }
        Changed |= removed > 0;
        return removed;
    }

    /// <summary>Writes the file, if anything changed; an empty one is deleted.</summary>
    public void Write()
    {
        if (!Changed)
            return;
        if (_tests.Count == 0)
        {
            File.Delete(FilePath);
            return;
        }
        File.WriteAllText(FilePath, JsonSerializer.Serialize(_tests, Json) + Environment.NewLine);
    }
}
