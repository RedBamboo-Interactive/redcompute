using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.NodeLink;

namespace RedCompute.Node.Build;

/// <summary>A typed parameter of a recipe: how the server's value is checked and the fixed argument it follows.</summary>
/// <summary>Where a parser local function leaves its reason (an out parameter cannot be captured).</summary>
internal sealed class ProblemBox
{
    public string? Text { get; set; }
}

public sealed record RecipeParameter(string Name, string Type, string Argument, bool Required, Regex? Pattern, string? PatternText,
    IReadOnlyList<string>? Values, long Min, long Max, int MaxLength)
{
    public const string Sha = "sha";
    public const string Guid = "guid";
    public const string Id = "id";
    public const string Enum = "enum";
    public const string Int = "int";

    public static readonly IReadOnlyList<string> Types = [Sha, Guid, Id, Enum, Int];
}

/// <summary>
/// One recipe of <c>node-recipes.v1</c>: a fixed executable and script of a named repository, fixed leading arguments and
/// typed parameters. What reaches the process is the executable, the leading arguments, the script's resolved path and
/// then each supplied parameter as its fixed argument followed by its checked value, as separate arguments (never a shell
/// line). The server supplies only the recipe's name, the expected commit and the parameters' values.
/// </summary>
public sealed record Recipe(string Name, string Description, string Repo, string Executable, IReadOnlyList<string> Arguments,
    string Script, int TimeoutMinutes, IReadOnlyList<RecipeParameter> Parameters)
{
    public const int DefaultTimeoutMinutes = 240;
    public const int MaxTimeoutMinutes = 24 * 60;

    /// <summary>
    /// Checks the server's <paramref name="supplied"/> parameter object against the schema and returns the argument pairs in
    /// manifest order, or null with <paramref name="problem"/>. Unknown, duplicate, missing or mistyped values are refused.
    /// </summary>
    public IReadOnlyList<(string Argument, string Value)>? Check(JsonElement supplied, out string? problem)
    {
        problem = null;
        if (supplied.ValueKind is not JsonValueKind.Object)
        {
            problem = "parameters must be a JSON object.";
            return null;
        }
        var byName = Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in supplied.EnumerateObject())
        {
            if (!byName.ContainsKey(member.Name))
            {
                problem = $"The recipe '{Name}' has no parameter '{member.Name}'.";
                return null;
            }
            if (!values.TryAdd(member.Name, member.Value))
            {
                problem = $"Parameter '{member.Name}' is given twice.";
                return null;
            }
        }
        var pairs = new List<(string, string)>();
        foreach (var parameter in Parameters)
        {
            if (!values.TryGetValue(parameter.Name, out var value))
            {
                if (parameter.Required)
                {
                    problem = $"Parameter '{parameter.Name}' is required.";
                    return null;
                }
                continue;
            }
            var box = new ProblemBox();
            if (Convert(parameter, value, box) is not { } text)
            {
                problem = box.Text;
                return null;
            }
            pairs.Add((parameter.Argument, text));
        }
        return pairs;
    }

    private static string? Convert(RecipeParameter parameter, JsonElement value, ProblemBox box)
    {
        
        string? Refuse(string why)
        {
            box.Text = $"Parameter '{parameter.Name}' {why}";
            return null;
        }
        if (parameter.Type == RecipeParameter.Int)
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
                return Refuse("must be a JSON integer.");
            return number < parameter.Min || number > parameter.Max
                ? Refuse($"must be between {parameter.Min} and {parameter.Max}.")
                : number.ToString(CultureInfo.InvariantCulture);
        }
        if (value.ValueKind != JsonValueKind.String) return Refuse("must be a string.");
        var text = value.GetString()!;
        if (text.Length == 0 || text.Length > parameter.MaxLength || text.Any(char.IsControl))
            return Refuse($"must be 1 to {parameter.MaxLength} characters with no control characters.");
        switch (parameter.Type)
        {
            case RecipeParameter.Sha:
                return BuildRuntimeProtocol.IsCommitSha(text) ? text : Refuse("must be a lower-case 40-character commit SHA.");
            case RecipeParameter.Guid:
                return text.Length == 36 && text == text.ToLowerInvariant() && System.Guid.TryParseExact(text, "D", out _)
                    ? text : Refuse("must be a lower-case GUID (D format).");
            case RecipeParameter.Enum:
                return parameter.Values!.Contains(text, StringComparer.Ordinal) ? text : Refuse($"must be one of {string.Join(", ", parameter.Values!)}.");
            default:
                // A value never starts like an option, so a script that parses its own arguments cannot be misled.
                return text[0] != '-' && parameter.Pattern!.IsMatch(text) ? text : Refuse("does not match the recipe's pattern.");
        }
    }
}

/// <summary>
/// <c>node-recipes.v1</c>, the manifest of the <c>build.v1</c> runtime (documented in <c>docs/node-recipes-v1.md</c>).
/// Parsed strictly: an unknown member, a duplicate name or a malformed recipe refuses the whole manifest.
/// </summary>
public sealed class RecipeManifest
{
    public const int MaxBytes = 256 * 1024;
    public const int MaxRecipes = 64;
    public const int MaxParameters = 24;

    private static readonly Regex ParameterName = new("^[a-z][a-zA-Z0-9]{0,31}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ArgumentName = new("^--?[A-Za-z][A-Za-z0-9-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex BareExecutable = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private RecipeManifest(IReadOnlyDictionary<string, Recipe> recipes) => Recipes = recipes;

    public IReadOnlyDictionary<string, Recipe> Recipes { get; }

    public static RecipeManifest? Parse(ReadOnlySpan<byte> bytes, out string? problem)
    {
        problem = null;
        if (bytes.Length is 0 or > MaxBytes)
        {
            problem = $"The manifest is 1 to {MaxBytes} bytes.";
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("The manifest is one JSON object.", out problem);
            string? schema = null;
            JsonElement recipes = default;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in root.EnumerateObject())
            {
                if (!seen.Add(member.Name)) return Fail($"'{member.Name}' appears twice.", out problem);
                switch (member.Name)
                {
                    case "schema": schema = member.Value.ValueKind == JsonValueKind.String ? member.Value.GetString() : null; break;
                    case "recipes": recipes = member.Value; break;
                    case "description": break;
                    default: return Fail($"Unknown manifest member '{member.Name}'.", out problem);
                }
            }
            if (schema != BuildRuntimeProtocol.ManifestSchema) return Fail($"The schema must be '{BuildRuntimeProtocol.ManifestSchema}'.", out problem);
            if (recipes.ValueKind != JsonValueKind.Object) return Fail("'recipes' is an object of named recipes.", out problem);
            var result = new Dictionary<string, Recipe>(StringComparer.Ordinal);
            foreach (var entry in recipes.EnumerateObject())
            {
                if (result.Count >= MaxRecipes) return Fail($"At most {MaxRecipes} recipes.", out problem);
                if (!BuildRuntimeProtocol.IsRecipeName(entry.Name)) return Fail($"'{entry.Name}' is not a recipe name (a-z, 0-9, '-', starting with a letter).", out problem);
                if (result.ContainsKey(entry.Name)) return Fail($"Recipe '{entry.Name}' appears twice.", out problem);
                var recipeBox = new ProblemBox();
                if (ParseRecipe(entry.Name, entry.Value, recipeBox) is not { } recipe)
                {
                    problem = recipeBox.Text;
                    return null;
                }
                result[entry.Name] = recipe;
            }
            if (result.Count == 0) return Fail("The manifest has no recipe.", out problem);
            return new RecipeManifest(result);
        }
        catch (JsonException error)
        {
            problem = "The manifest is not valid JSON: " + error.Message;
            return null;
        }
    }

    private static RecipeManifest? Fail(string why, out string? problem)
    {
        problem = why;
        return null;
    }

    private static Recipe? ParseRecipe(string name, JsonElement element, ProblemBox box)
    {
        
        Recipe? Refuse(string why)
        {
            box.Text = $"Recipe '{name}': {why}";
            return null;
        }
        if (element.ValueKind != JsonValueKind.Object) return Refuse("must be an object.");
        string? repo = null, executable = null, script = null, description = "";
        var leading = new List<string>();
        var timeout = Recipe.DefaultTimeoutMinutes;
        var parameters = new List<RecipeParameter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in element.EnumerateObject())
        {
            if (!seen.Add(member.Name)) return Refuse($"'{member.Name}' appears twice.");
            var value = member.Value;
            switch (member.Name)
            {
                case "description":
                    if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > 400) return Refuse("description is a string of at most 400 characters.");
                    description = value.GetString()!;
                    break;
                case "repo": repo = value.ValueKind == JsonValueKind.String ? value.GetString() : null; break;
                case "executable": executable = value.ValueKind == JsonValueKind.String ? value.GetString() : null; break;
                case "script": script = value.ValueKind == JsonValueKind.String ? value.GetString() : null; break;
                case "timeoutMinutes":
                    if (!value.TryGetInt32(out timeout) || timeout is < 1 or > Recipe.MaxTimeoutMinutes) return Refuse($"timeoutMinutes is 1 to {Recipe.MaxTimeoutMinutes}.");
                    break;
                case "arguments":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 16) return Refuse("arguments is an array of at most 16 strings.");
                    foreach (var argument in value.EnumerateArray())
                    {
                        if (argument.ValueKind != JsonValueKind.String || argument.GetString() is not { Length: > 0 and <= 200 } text || text.Any(char.IsControl))
                            return Refuse("each argument is a string of 1 to 200 characters with no control characters.");
                        leading.Add(text);
                    }
                    break;
                case "parameters":
                    if (value.ValueKind != JsonValueKind.Object) return Refuse("parameters is an object.");
                    foreach (var parameter in value.EnumerateObject())
                    {
                        if (parameters.Count >= MaxParameters) return Refuse($"at most {MaxParameters} parameters.");
                        if (ParseParameter(name, parameter.Name, parameter.Value, box) is not { } parsed) return null;
                        if (parameters.Any(p => p.Name == parsed.Name || p.Argument == parsed.Argument)) return Refuse($"parameter '{parsed.Name}' repeats a name or argument.");
                        parameters.Add(parsed);
                    }
                    break;
                default: return Refuse($"unknown member '{member.Name}'.");
            }
        }
        if (!BuildRuntimeProtocol.IsRepoName(repo)) return Refuse("repo names a repository (a-z, 0-9, '.', '_', '-').");
        if (executable is null || !(BareExecutable.IsMatch(executable) || (Path.IsPathFullyQualified(executable) && executable.Length <= 260 && !executable.Any(char.IsControl))))
            return Refuse("executable is a bare program name or an absolute path.");
        if (script is null || !SafeRelativePath(script)) return Refuse("script is a relative path of plain segments inside the repository.");
        return new Recipe(name, description!, repo!, executable, leading, script, timeout, parameters);
    }

    private static RecipeParameter? ParseParameter(string recipe, string name, JsonElement element, ProblemBox box)
    {
        
        RecipeParameter? Refuse(string why)
        {
            box.Text = $"Recipe '{recipe}', parameter '{name}': {why}";
            return null;
        }
        if (!ParameterName.IsMatch(name)) return Refuse("a parameter name is a letter then letters or digits.");
        if (element.ValueKind != JsonValueKind.Object) return Refuse("must be an object.");
        string? type = null, argument = null, pattern = null;
        var required = false;
        List<string>? values = null;
        long min = long.MinValue, max = long.MaxValue;
        var maxLength = 128;
        var hasMin = false;
        var hasMax = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in element.EnumerateObject())
        {
            if (!seen.Add(member.Name)) return Refuse($"'{member.Name}' appears twice.");
            var value = member.Value;
            switch (member.Name)
            {
                case "type": type = value.ValueKind == JsonValueKind.String ? value.GetString() : null; break;
                case "argument": argument = value.ValueKind == JsonValueKind.String ? value.GetString() : null; break;
                case "required":
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Refuse("required is true or false.");
                    required = value.GetBoolean();
                    break;
                case "pattern": pattern = value.ValueKind == JsonValueKind.String ? value.GetString() : null; break;
                case "maxLength":
                    if (!value.TryGetInt32(out maxLength) || maxLength is < 1 or > 256) return Refuse("maxLength is 1 to 256.");
                    break;
                case "min":
                    if (!value.TryGetInt64(out min)) return Refuse("min is an integer.");
                    hasMin = true;
                    break;
                case "max":
                    if (!value.TryGetInt64(out max)) return Refuse("max is an integer.");
                    hasMax = true;
                    break;
                case "values":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is 0 or > 64) return Refuse("values is an array of 1 to 64 strings.");
                    values = [];
                    foreach (var item in value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 128 } text
                            || text.Any(char.IsControl) || text[0] == '-' || values.Contains(text))
                            return Refuse("each value is a distinct string of 1 to 128 characters, with no control characters and no leading '-'.");
                        values.Add(text);
                    }
                    break;
                default: return Refuse($"unknown member '{member.Name}'.");
            }
        }
        if (type is null || !RecipeParameter.Types.Contains(type)) return Refuse($"type is one of {string.Join(", ", RecipeParameter.Types)}.");
        if (argument is null || !ArgumentName.IsMatch(argument)) return Refuse("argument is the fixed option the value follows, such as -Commit or --commit.");
        if (type == RecipeParameter.Enum && values is null) return Refuse("an enum lists its values.");
        if (type != RecipeParameter.Enum && values is not null) return Refuse("only an enum lists values.");
        if (type == RecipeParameter.Int && (!hasMin || !hasMax || min > max)) return Refuse("an int has min and max, min not above max.");
        if (type != RecipeParameter.Int && (hasMin || hasMax)) return Refuse("only an int has min and max.");
        Regex? regex = null;
        if (type == RecipeParameter.Id)
        {
            if (pattern is not { Length: > 0 and <= 200 } || pattern[0] != '^' || !pattern.EndsWith('$'))
                return Refuse("an id has a pattern anchored with ^ and $.");
            try
            {
                regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            }
            catch (ArgumentException)
            {
                return Refuse("the pattern is not a valid (non-backtracking) regular expression.");
            }
        }
        else if (pattern is not null) return Refuse("only an id has a pattern.");
        if (type is RecipeParameter.Sha) maxLength = 40;
        if (type is RecipeParameter.Guid) maxLength = 36;
        return new RecipeParameter(name, type, argument, required, regex, pattern, values, min, max, maxLength);
    }

    /// <summary>A relative path of plain segments: no root, no drive, no <c>..</c>, no empty or dotted-only segment.</summary>
    internal static bool SafeRelativePath(string path)
    {
        if (path.Length is 0 or > 260 || path.Any(char.IsControl) || Path.IsPathRooted(path) || path.Contains(':') || path.Contains('\\')) return false;
        return path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..") && segment.TrimEnd('.', ' ').Length == segment.Length
            && segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) < 0);
    }
}
