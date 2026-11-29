#:property PublishAot=false

// Generates the REST DTOs, enums and endpoint methods of TossInvestSharp from the official OpenAPI document.
// Usage: dotnet run tools/generate.cs -- [--out <dir>] [--spec <file>] [--fetch]
// --spec reads another copy of the document (default spec/openapi.json, downloaded when missing or with --fetch).
// Anything the rules below do not cover fails the run: this is rerun on future spec versions, and silent wrong
// output is worse than a failed generation.

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

try
{
    return await Generator.RunAsync(args);
}
catch (GeneratorException ex)
{
    Console.Error.WriteLine($"generate: error: {ex.Message}");
    return 1;
}

sealed class GeneratorException(string message) : Exception(message);

enum Kind { String, Int, Long, Bool, Decimal, DateTimeOffset, Date, Enum, Model, List }

sealed record CsType(Kind Kind, string Name, CsType? Item = null)
{
    public bool IsValueType => Kind is not (Kind.String or Kind.Model or Kind.List);
    public string Text => Kind == Kind.List ? $"IReadOnlyList<{Item!.Text}>" : Name;
}

sealed record Prop(string JsonName, string CsName, CsType Type, bool Nullable, bool Required);

sealed record Model(string Name, List<Prop> Props);

sealed class EnumDef(string name, List<string> values, string firstSeen)
{
    public string Name { get; } = name;
    public List<string> Values { get; } = values;
    public string FirstSeen { get; } = firstSeen;
}

sealed record Param(string WireName, string CsName, string In, CsType Type, bool Required);

sealed record Operation(
    string Method, string Path, string Name, List<Param> Params, string? BodyType, bool EmptyBody,
    CsType? Result, string RateLimitGroup, bool Account, bool NonIdempotent);

static class Generator
{
    const string SpecUrl = "https://openapi.tossinvest.com/openapi-docs/latest/openapi.json";
    const string AccountHeader = "X-Tossinvest-Account";
    const string AuthTagGroup = "인증";
    const string AuthOperation = "issueOAuth2Token";

    // x-tagGroups name -> generated class. A tag group missing here fails the run.
    static readonly (string TagGroup, string ClassName)[] Groups =
    [
        ("시세·종목 정보", "MarketApi"),
        ("계좌·자산", "AccountApi"),
        ("주문", "OrdersApi"),
        ("조건주문", "ConditionalOrdersApi"),
    ];

    // Hand-written in the transport.
    static readonly HashSet<string> SkippedSchemas =
        ["ApiResponse", "ErrorResponse", "ApiError", "OAuth2TokenRequest", "OAuth2TokenResponse", "OAuth2ErrorResponse"];

    // Schemas whose top-level oneOf of inline objects becomes one class with the union of the variants' properties.
    static readonly HashSet<string> UnionSchemas = ["OrderCreateRequest"];

    // Inline enums are keyed by property or parameter name plus value set. A name that maps to one value set
    // gets PascalCase(name); a name that maps to several needs every value set listed here, or the run fails.
    // An entry may point at a named schema enum when the value sets are equal.
    static readonly (string Name, string[] Values, string TypeName)[] InlineEnumNames =
    [
        ("status", ["SCHEDULED", "ACTIVE", "DELISTED"], "ListingStatus"),
        ("status", ["OPEN", "CLOSED"], "OrderStatusFilter"),
        ("status", ["WATCHING", "PAUSED", "ORDERING", "ORDERED", "COMPLETED", "EXPIRED"], "ConditionalOrderStatus"),
        ("status", ["WATCHING", "HOLDING", "PAUSED", "ORDERING", "ORDERED", "COMPLETED", "EXPIRED", "CANCELED"], "ConditionStatus"),
        ("type", ["MARKET_TRADING_AMOUNT", "MARKET_TRADING_VOLUME", "TOP_GAINERS", "TOP_LOSERS", "TOSS_SECURITIES_TRADING_AMOUNT", "TOSS_SECURITIES_TRADING_VOLUME"], "RankingType"),
        ("type", ["TOP_GAINERS", "MARKET_TRADING_AMOUNT"], "SectorRankingType"),
        ("type", ["SINGLE", "OCO", "OTO"], "ConditionalOrderType"),
        ("type", ["STOP", "PROFIT_RATE"], "ConditionType"),
        ("market", ["KOSPI", "KOSDAQ", "NYSE", "NASDAQ", "AMEX", "KR_ETC", "US_ETC"], "StockMarket"),
        ("market", ["KR", "US"], "MarketCountry"),
        ("duration", ["realtime", "1d", "1w", "1mo", "3mo", "6mo", "1y"], "RankingDuration"),
        ("duration", ["1d", "1w", "1mo", "3mo", "6mo", "1y"], "SectorDuration"),
        ("interval", ["1m", "1d"], "CandleInterval"),
        ("interval", ["1d", "1w", "1mo", "1y"], "InvestorTradingInterval"),
        ("symbol", ["KOSPI", "KOSDAQ"], "InvestorTradingMarket"),
        ("side", ["BUY", "SELL"], "OrderSide"),
        ("orderSide", ["BUY", "SELL"], "OrderSide"),
        ("transactionTypes", ["BUY", "SELL", "SECURITIES_TRANSFER_IN", "SECURITIES_TRANSFER_OUT", "DEPOSIT", "WITHDRAWAL", "EXCHANGE_IN", "EXCHANGE_OUT", "DIVIDEND", "INTEREST", "FEE"], "TransactionType"),
    ];

    // Enum wire values that are not identifiers.
    static readonly Dictionary<string, string> EnumMemberNames = new()
    {
        ["1m"] = "OneMinute",
        ["1d"] = "OneDay",
        ["1w"] = "OneWeek",
        ["1mo"] = "OneMonth",
        ["3mo"] = "ThreeMonths",
        ["6mo"] = "SixMonths",
        ["1y"] = "OneYear",
    };

    static readonly HashSet<string> Annotations =
        ["description", "example", "examples", "title", "default", "pattern", "minimum", "maximum", "minLength", "maxLength", "minItems", "maxItems", "readOnly", "writeOnly", "deprecated"];

    static readonly HashSet<string> CSharpKeywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
        "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
        "using", "virtual", "void", "volatile", "while",
    ];

    static JsonElement s_schemas;
    static readonly Dictionary<string, EnumDef> s_enums = new(StringComparer.Ordinal);
    static readonly Dictionary<string, List<(string[] Values, string Where)>> s_inlineEnumUses = new(StringComparer.Ordinal);
    static readonly HashSet<int> s_usedTableEntries = [];
    static string s_version = "";

    public static async Task<int> RunAsync(string[] args)
    {
        string root = RepoRoot();
        string outDir = Path.Combine(root, "src", "TossInvestSharp", "Generated");
        string specPath = Path.Combine(root, "spec", "openapi.json");
        bool fetch = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length:
                    outDir = Path.GetFullPath(args[++i]);
                    break;
                case "--spec" when i + 1 < args.Length:
                    specPath = Path.GetFullPath(args[++i]);
                    break;
                case "--fetch":
                    fetch = true;
                    break;
                default:
                    throw Fail($"unknown argument '{args[i]}'. Usage: dotnet run tools/generate.cs -- [--out <dir>] [--spec <file>] [--fetch]");
            }
        }

        if (fetch || !File.Exists(specPath))
        {
            Console.WriteLine($"Downloading {SpecUrl}");
            using HttpClient http = new();
            byte[] bytes = await http.GetByteArrayAsync(SpecUrl);
            Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
            await File.WriteAllBytesAsync(specPath, bytes);
        }

        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllBytesAsync(specPath));
        JsonElement spec = doc.RootElement;
        s_version = spec.GetProperty("info").GetProperty("version").GetString() ?? throw Fail("info.version is missing");
        s_schemas = spec.GetProperty("components").GetProperty("schemas");

        List<Model> models = BuildModels();
        Dictionary<string, List<Operation>> groups = BuildOperations(spec);
        ValidateEnums(models);

        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            ["Models.g.cs"] = EmitModels(models),
            ["Enums.g.cs"] = EmitEnums(),
            ["GeneratedQuery.g.cs"] = EmitQuerySupport(),
            ["GeneratedArguments.g.cs"] = EmitArgumentSupport(),
            ["TossInvestClient.g.cs"] = EmitClient(),
        };
        foreach ((string _, string className) in Groups)
        {
            files[className + ".g.cs"] = EmitGroup(className, groups[className]);
        }

        Directory.CreateDirectory(outDir);
        foreach (string stale in Directory.GetFiles(outDir, "*.g.cs"))
        {
            if (!files.ContainsKey(Path.GetFileName(stale)))
            {
                File.Delete(stale);
                Console.WriteLine($"Deleted stale {Path.GetFileName(stale)}");
            }
        }

        UTF8Encoding utf8 = new(encoderShouldEmitUTF8Identifier: false);
        foreach ((string name, string content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            File.WriteAllText(Path.Combine(outDir, name), content, utf8);
        }

        Console.WriteLine($"Spec {s_version}: {models.Count} models, {s_enums.Count} enums");
        foreach ((string _, string className) in Groups)
        {
            Console.WriteLine($"  {className}: {groups[className].Count} methods");
        }
        Console.WriteLine($"Wrote {files.Count} files to {outDir}");
        return 0;
    }

    static string RepoRoot([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, ".."));

    static GeneratorException Fail(string message) => new(message);

    // ---------------------------------------------------------------- schemas

    static List<Model> BuildModels()
    {
        List<Model> models = [];
        foreach (JsonProperty schema in s_schemas.EnumerateObject())
        {
            string name = schema.Name;
            if (SkippedSchemas.Contains(name))
            {
                continue;
            }

            RequireIdentifier(name, $"schema '{name}'");
            JsonElement s = schema.Value;
            if (Str(s, "type") == "string" && s.TryGetProperty("enum", out _))
            {
                OnlyKeys(s, name, "type", "enum");
                s_enums.Add(name, new EnumDef(name, EnumValues(s, name), name));
                continue;
            }

            if (UnionSchemas.Contains(name))
            {
                s = MergeUnion(name, s);
            }

            models.Add(BuildModel(name, s));
        }

        return models;
    }

    static Model BuildModel(string name, JsonElement s)
    {
        OnlyKeys(s, name, "type", "properties", "required");
        if (Str(s, "type") != "object")
        {
            throw Fail($"schema '{name}': only object and string enum schemas are supported");
        }

        HashSet<string> required = s.TryGetProperty("required", out JsonElement req)
            ? req.EnumerateArray().Select(r => r.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];
        List<Prop> props = [];
        if (s.TryGetProperty("properties", out JsonElement properties))
        {
            foreach (JsonProperty p in properties.EnumerateObject())
            {
                string where = $"{name}.{p.Name}";
                (CsType type, bool nullable) = Resolve(p.Value, where, p.Name);
                string csName = Pascal(p.Name, where);
                if (csName == name)
                {
                    throw Fail($"{where}: property name equals its class name");
                }

                if (props.Any(x => x.CsName == csName))
                {
                    throw Fail($"{where}: two properties map to '{csName}'");
                }

                props.Add(new Prop(p.Name, csName, type, nullable, required.Contains(p.Name)));
            }
        }

        foreach (string r in required)
        {
            if (!props.Any(p => p.JsonName == r))
            {
                throw Fail($"schema '{name}': required property '{r}' is not defined");
            }
        }

        return new Model(name, props);
    }

    // A property shared by the variants must be identical, except that string enums may differ in values (union).
    // A property is required only when every variant requires it.
    static JsonElement MergeUnion(string name, JsonElement s)
    {
        OnlyKeys(s, name, "oneOf");
        List<JsonElement> variants = [.. s.GetProperty("oneOf").EnumerateArray()];
        JsonObject props = [];
        HashSet<string>? required = null;
        foreach (JsonElement v in variants)
        {
            string where = $"{name}/{Str(v, "title") ?? "variant"}";
            OnlyKeys(v, where, "type", "properties", "required");
            if (Str(v, "type") != "object" || !v.TryGetProperty("properties", out JsonElement vProps))
            {
                throw Fail($"{where}: union variants must be inline objects with properties");
            }

            HashSet<string> vRequired = v.TryGetProperty("required", out JsonElement r)
                ? r.EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal)
                : [];
            required = required == null ? vRequired : [.. required.Intersect(vRequired)];
            foreach (JsonProperty p in vProps.EnumerateObject())
            {
                JsonObject incoming = StripAnnotations(JsonNode.Parse(p.Value.GetRawText())!.AsObject());
                if (props[p.Name] is not JsonObject existing)
                {
                    props[p.Name] = incoming;
                    continue;
                }

                if (JsonNode.DeepEquals(existing, incoming))
                {
                    continue;
                }

                JsonObject a = (JsonObject)existing.DeepClone();
                JsonObject b = (JsonObject)incoming.DeepClone();
                JsonNode? aEnum = a["enum"];
                JsonNode? bEnum = b["enum"];
                a.Remove("enum");
                b.Remove("enum");
                if (aEnum == null || bEnum == null || !JsonNode.DeepEquals(a, b))
                {
                    throw Fail($"{where}.{p.Name}: the union variants define this property differently");
                }

                List<string> values = [.. aEnum.AsArray().Select(x => x!.GetValue<string>())];
                values.AddRange(bEnum.AsArray().Select(x => x!.GetValue<string>()).Where(x => !values.Contains(x)));
                existing["enum"] = new JsonArray([.. values.Select(x => (JsonNode)JsonValue.Create(x))]);
            }
        }

        JsonObject merged = new()
        {
            ["type"] = "object",
            ["required"] = new JsonArray([.. required!.Select(x => (JsonNode)JsonValue.Create(x))]),
            ["properties"] = props,
        };
        return JsonSerializer.SerializeToElement(merged);
    }

    static JsonObject StripAnnotations(JsonObject o)
    {
        foreach (string key in o.Select(p => p.Key).Where(Annotations.Contains).ToList())
        {
            o.Remove(key);
        }

        return o;
    }

    static (CsType Type, bool Nullable) Resolve(JsonElement s, string where, string name)
    {
        if (s.ValueKind != JsonValueKind.Object)
        {
            throw Fail($"{where}: schema is not an object");
        }

        OnlyKeys(s, where, "type", "format", "enum", "items", "$ref", "allOf", "oneOf", "nullable");
        bool nullable = false;
        if (s.TryGetProperty("nullable", out JsonElement n))
        {
            nullable = n.ValueKind == JsonValueKind.True
                || (n.ValueKind == JsonValueKind.False ? false : throw Fail($"{where}: 'nullable' must be a boolean"));
        }

        if (s.TryGetProperty("$ref", out _))
        {
            OnlyKeys(s, where, "$ref", "nullable");
            return (RefType(s, where), nullable);
        }

        if (s.TryGetProperty("allOf", out JsonElement allOf))
        {
            OnlyKeys(s, where, "allOf", "nullable", "type");
            if (s.TryGetProperty("type", out _) && Str(s, "type") != "object")
            {
                throw Fail($"{where}: allOf with a type other than object");
            }

            if (allOf.GetArrayLength() != 1 || !allOf[0].TryGetProperty("$ref", out _))
            {
                throw Fail($"{where}: allOf is supported only with a single $ref");
            }

            OnlyKeys(allOf[0], where, "$ref");
            return (RefType(allOf[0], where), nullable);
        }

        if (s.TryGetProperty("oneOf", out JsonElement oneOf))
        {
            OnlyKeys(s, where, "oneOf");
            List<JsonElement> options = [.. oneOf.EnumerateArray()];
            List<JsonElement> nonNull = [.. options.Where(o => !IsNullSchema(o))];
            if (options.Count != 2 || nonNull.Count != 1)
            {
                throw Fail($"{where}: oneOf is supported only as [X, {{ type: null }}]");
            }

            return (Resolve(nonNull[0], where, name).Type, true);
        }

        if (!s.TryGetProperty("type", out JsonElement typeEl))
        {
            throw Fail($"{where}: schema has neither type nor $ref");
        }

        string type;
        if (typeEl.ValueKind == JsonValueKind.Array)
        {
            List<string> types = [.. typeEl.EnumerateArray().Select(t => t.GetString()!)];
            if (types.Count != 2 || !types.Contains("null"))
            {
                throw Fail($"{where}: type list [{string.Join(", ", types)}] is not supported");
            }

            type = types.Single(t => t != "null");
            nullable = true;
        }
        else
        {
            type = typeEl.GetString()!;
        }

        string? format = Str(s, "format");
        switch (type)
        {
            case "string" when s.TryGetProperty("enum", out _):
                OnlyKeys(s, where, "type", "enum", "nullable");
                return (InlineEnum(s, where, name), nullable);
            case "string":
                OnlyKeys(s, where, "type", "format", "nullable");
                CsType t = format switch
                {
                    null => new CsType(Kind.String, "string"),
                    "decimal" => new CsType(Kind.Decimal, "decimal"),
                    "date-time" => new CsType(Kind.DateTimeOffset, "DateTimeOffset"),
                    "date" => new CsType(Kind.Date, "DateTime"),
                    _ => throw Fail($"{where}: string format '{format}' is not supported"),
                };
                return (t, nullable);
            case "integer":
                OnlyKeys(s, where, "type", "format", "nullable");
                return (format switch
                {
                    null or "int32" => new CsType(Kind.Int, "int"),
                    "int64" => new CsType(Kind.Long, "long"),
                    _ => throw Fail($"{where}: integer format '{format}' is not supported"),
                }, nullable);
            case "boolean":
                OnlyKeys(s, where, "type", "nullable");
                return (new CsType(Kind.Bool, "bool"), nullable);
            case "array":
                OnlyKeys(s, where, "type", "items", "nullable");
                if (!s.TryGetProperty("items", out JsonElement items))
                {
                    throw Fail($"{where}: array without items");
                }

                (CsType item, bool itemNullable) = Resolve(items, where + "[]", name);
                if (itemNullable)
                {
                    throw Fail($"{where}: arrays of nullable items are not supported");
                }

                return (new CsType(Kind.List, "", item), nullable);
            default:
                throw Fail($"{where}: type '{type}' is not supported (inline objects and numbers need a generator rule)");
        }
    }

    static bool IsNullSchema(JsonElement s) =>
        s.ValueKind == JsonValueKind.Object && Str(s, "type") == "null" && s.EnumerateObject().Count() == 1;

    static CsType RefType(JsonElement s, string where)
    {
        const string prefix = "#/components/schemas/";
        string r = Str(s, "$ref")!;
        if (!r.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw Fail($"{where}: $ref '{r}' is not a component schema");
        }

        string name = r[prefix.Length..];
        if (!s_schemas.TryGetProperty(name, out JsonElement target))
        {
            throw Fail($"{where}: $ref '{r}' does not exist");
        }

        if (SkippedSchemas.Contains(name))
        {
            throw Fail($"{where}: references '{name}', which the transport handles by hand");
        }

        bool isEnum = Str(target, "type") == "string" && target.TryGetProperty("enum", out _);
        return new CsType(isEnum ? Kind.Enum : Kind.Model, name);
    }

    static List<string> EnumValues(JsonElement s, string where)
    {
        List<string> values = [];
        foreach (JsonElement v in s.GetProperty("enum").EnumerateArray())
        {
            string value = v.ValueKind == JsonValueKind.String
                ? v.GetString()!
                : throw Fail($"{where}: enum value {v.GetRawText()} is not a string");
            if (values.Contains(value))
            {
                throw Fail($"{where}: duplicate enum value '{value}'");
            }

            values.Add(value);
        }

        return values.Count > 0 ? values : throw Fail($"{where}: empty enum");
    }

    static CsType InlineEnum(JsonElement s, string where, string name)
    {
        List<string> values = EnumValues(s, where);
        if (!s_inlineEnumUses.TryGetValue(name, out List<(string[] Values, string Where)>? uses))
        {
            s_inlineEnumUses[name] = uses = [];
        }

        uses.Add(([.. values], where));

        int entry = Array.FindIndex(InlineEnumNames, e => e.Name == name && SameSet(e.Values, values));
        string typeName = entry >= 0 ? InlineEnumNames[entry].TypeName : Pascal(name, where);
        if (entry >= 0)
        {
            s_usedTableEntries.Add(entry);
        }

        if (s_enums.TryGetValue(typeName, out EnumDef? existing))
        {
            if (!SameSet(existing.Values, values))
            {
                throw Fail($"{where}: enum name '{typeName}' is already used by {existing.FirstSeen} with other values; add a naming table entry");
            }
        }
        else
        {
            s_enums.Add(typeName, new EnumDef(typeName, values, where));
        }

        return new CsType(Kind.Enum, typeName);
    }

    static bool SameSet(IEnumerable<string> a, IEnumerable<string> b) =>
        a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    static void ValidateEnums(List<Model> models)
    {
        foreach ((string name, List<(string[] Values, string Where)> uses) in s_inlineEnumUses)
        {
            List<string[]> sets = [];
            foreach ((string[] values, string _) in uses)
            {
                if (!sets.Any(x => SameSet(x, values)))
                {
                    sets.Add(values);
                }
            }

            if (sets.Count < 2)
            {
                continue;
            }

            foreach ((string[] values, string where) in uses)
            {
                if (!InlineEnumNames.Any(e => e.Name == name && SameSet(e.Values, values)))
                {
                    throw Fail($"{where}: '{name}' has {sets.Count} enum value sets; add [{string.Join(", ", values)}] to the naming table");
                }
            }
        }

        foreach (Model m in models)
        {
            if (s_enums.ContainsKey(m.Name))
            {
                throw Fail($"enum name '{m.Name}' collides with a model");
            }
        }

        for (int i = 0; i < InlineEnumNames.Length; i++)
        {
            if (!s_usedTableEntries.Contains(i))
            {
                Console.Error.WriteLine($"generate: warning: naming table entry '{InlineEnumNames[i].Name}' -> {InlineEnumNames[i].TypeName} matched nothing");
            }
        }
    }

    // ---------------------------------------------------------------- operations

    static Dictionary<string, List<Operation>> BuildOperations(JsonElement spec)
    {
        Dictionary<string, string> tagToGroup = new(StringComparer.Ordinal);
        foreach (JsonElement g in spec.GetProperty("x-tagGroups").EnumerateArray())
        {
            string groupName = Str(g, "name")!;
            string className = groupName == AuthTagGroup
                ? ""
                : Groups.FirstOrDefault(x => x.TagGroup == groupName).ClassName
                    ?? throw Fail($"x-tagGroups: new tag group '{groupName}'; add it to the group table");
            foreach (JsonElement tag in g.GetProperty("tags").EnumerateArray())
            {
                tagToGroup.Add(tag.GetString()!, className);
            }
        }

        Dictionary<string, List<Operation>> groups = Groups.ToDictionary(g => g.ClassName, _ => new List<Operation>());
        foreach (JsonProperty path in spec.GetProperty("paths").EnumerateObject())
        {
            foreach (JsonProperty op in path.Value.EnumerateObject())
            {
                string where = $"{op.Name.ToUpperInvariant()} {path.Name}";
                if (op.Name is not ("get" or "post" or "put" or "delete"))
                {
                    throw Fail($"{path.Name}: path item key '{op.Name}' is not supported");
                }

                string opId = Str(op.Value, "operationId") ?? throw Fail($"{where}: no operationId");
                where = $"{where} ({opId})";
                List<string> tags = op.Value.TryGetProperty("tags", out JsonElement t)
                    ? [.. t.EnumerateArray().Select(x => x.GetString()!)]
                    : [];
                if (tags.Count != 1)
                {
                    throw Fail($"{where}: expected exactly one tag");
                }

                string className = tagToGroup.TryGetValue(tags[0], out string? c)
                    ? c
                    : throw Fail($"{where}: tag '{tags[0]}' is in no x-tagGroups group");
                if (className.Length == 0)
                {
                    if (opId != AuthOperation)
                    {
                        throw Fail($"{where}: new operation in the '{AuthTagGroup}' group");
                    }

                    continue;
                }

                Operation operation = BuildOperation(op.Name, path.Name, opId, op.Value, spec, where);
                if (groups[className].Any(x => x.Name == operation.Name))
                {
                    throw Fail($"{where}: duplicate method name {operation.Name}");
                }

                groups[className].Add(operation);
            }
        }

        return groups;
    }

    static Operation BuildOperation(string method, string path, string opId, JsonElement op, JsonElement spec, string where)
    {
        Match rl = Regex.Match(Str(op, "description") ?? "", @"\*\*Rate Limits Group\*\*: `([A-Z0-9_]+)`\s*$");
        if (!rl.Success)
        {
            throw Fail($"{where}: description does not end with a Rate Limits Group");
        }

        bool account = false;
        List<Param> parameters = [];
        if (op.TryGetProperty("parameters", out JsonElement ps))
        {
            foreach (JsonElement raw in ps.EnumerateArray())
            {
                JsonElement p = ResolveParameter(raw, spec, where);
                string name = Str(p, "name")!;
                string pWhere = $"{where} parameter '{name}'";
                foreach (JsonProperty key in p.EnumerateObject())
                {
                    if (key.Name is not ("name" or "in" or "required" or "schema" or "description" or "style" or "explode" or "example" or "examples"))
                    {
                        throw Fail($"{pWhere}: unsupported key '{key.Name}'");
                    }
                }

                string location = Str(p, "in")!;
                bool required = p.TryGetProperty("required", out JsonElement r) && r.GetBoolean();
                if (location == "header")
                {
                    if (name != AccountHeader || !required)
                    {
                        throw Fail($"{pWhere}: only the required {AccountHeader} header is supported");
                    }

                    account = true;
                    continue;
                }

                (CsType type, bool nullable) = Resolve(p.GetProperty("schema"), pWhere, name);
                if (nullable)
                {
                    throw Fail($"{pWhere}: nullable parameters are not supported");
                }

                bool explodeFalse = p.TryGetProperty("explode", out JsonElement ex) && ex.ValueKind == JsonValueKind.False;
                string? style = Str(p, "style");
                bool ok = location switch
                {
                    "path" => required && type.Kind is Kind.String or Kind.Enum,
                    "query" => style is null or "form" && type.Kind switch
                    {
                        Kind.String or Kind.Int or Kind.Bool or Kind.DateTimeOffset or Kind.Date or Kind.Enum => !explodeFalse,
                        Kind.List => explodeFalse && type.Item!.Kind is Kind.String or Kind.Enum,
                        _ => false,
                    },
                    _ => false,
                };
                if (!ok)
                {
                    throw Fail($"{pWhere}: {location} parameter of type {type.Kind}{(type.Item != null ? " of " + type.Item.Kind : "")} is not supported (arrays need explode: false)");
                }

                string csName = Camel(name, pWhere);
                if (csName is "query" or "request" or "cancellationToken" || parameters.Any(x => x.CsName == csName))
                {
                    throw Fail($"{pWhere}: parameter name '{csName}' collides");
                }

                parameters.Add(new Param(name, csName, location, type, required));
            }
        }

        List<string> templateNames = [.. Regex.Matches(path, @"\{([^}]+)\}").Select(m => m.Groups[1].Value)];
        List<string> pathParams = [.. parameters.Where(p => p.In == "path").Select(p => p.WireName)];
        if (!SameSet(templateNames, pathParams) || templateNames.Count != pathParams.Count)
        {
            throw Fail($"{where}: path template and path parameters do not match");
        }

        string? bodyType = null;
        bool emptyBody = false;
        if (op.TryGetProperty("requestBody", out JsonElement body))
        {
            (bodyType, emptyBody) = RequestBody(body, where);
        }

        return new Operation(
            method, path, Pascal(opId, where) + "Async",
            [.. parameters.Where(p => p.Required), .. parameters.Where(p => !p.Required)],
            bodyType, emptyBody, Response(op.GetProperty("responses"), where), rl.Groups[1].Value, account,
            NonIdempotent: method == "post" && templateNames.Count == 0);
    }

    static JsonElement ResolveParameter(JsonElement p, JsonElement spec, string where)
    {
        const string prefix = "#/components/parameters/";
        if (!p.TryGetProperty("$ref", out JsonElement r))
        {
            return p;
        }

        string target = r.GetString()!;
        return target.StartsWith(prefix, StringComparison.Ordinal)
            && spec.GetProperty("components").GetProperty("parameters").TryGetProperty(target[prefix.Length..], out JsonElement resolved)
            ? resolved
            : throw Fail($"{where}: parameter $ref '{target}' cannot be resolved");
    }

    static (string? BodyType, bool EmptyBody) RequestBody(JsonElement body, string where)
    {
        bool required = body.TryGetProperty("required", out JsonElement r) && r.GetBoolean();
        JsonElement content = body.GetProperty("content");
        if (content.EnumerateObject().Count() != 1 || !content.TryGetProperty("application/json", out JsonElement json))
        {
            throw Fail($"{where}: request body must be application/json only");
        }

        JsonElement schema = json.GetProperty("schema");
        if (schema.TryGetProperty("$ref", out _))
        {
            OnlyKeys(schema, where, "$ref");
            CsType type = RefType(schema, where + " request body");
            return required && type.Kind == Kind.Model
                ? (type.Name, false)
                : throw Fail($"{where}: request body must be a required object schema");
        }

        // An optional untyped object body: send {}.
        if (!required && Str(schema, "type") == "object" && schema.EnumerateObject().All(p => p.Name == "type" || Annotations.Contains(p.Name)))
        {
            return (null, true);
        }

        throw Fail($"{where}: request body schema is not supported");
    }

    static CsType? Response(JsonElement responses, string where)
    {
        List<JsonProperty> success = [.. responses.EnumerateObject().Where(r => r.Name.StartsWith('2'))];
        if (success.Count != 1)
        {
            throw Fail($"{where}: expected exactly one 2xx response");
        }

        JsonProperty ok = success[0];
        if (ok.Name == "204")
        {
            return ok.Value.TryGetProperty("content", out _)
                ? throw Fail($"{where}: 204 response with content")
                : null;
        }

        if (ok.Name != "200"
            || !ok.Value.TryGetProperty("content", out JsonElement content)
            || content.EnumerateObject().Count() != 1
            || !content.TryGetProperty("application/json", out JsonElement json))
        {
            throw Fail($"{where}: success response must be 200 application/json or 204");
        }

        JsonElement schema = json.GetProperty("schema");
        if (!schema.TryGetProperty("allOf", out JsonElement allOf)
            || allOf.GetArrayLength() != 2
            || Str(allOf[0], "$ref") != "#/components/schemas/ApiResponse"
            || !allOf[1].TryGetProperty("properties", out JsonElement props)
            || props.EnumerateObject().Count() != 1
            || !props.TryGetProperty("result", out JsonElement result))
        {
            throw Fail($"{where}: response is not allOf [ApiResponse, {{ properties: {{ result }} }}]");
        }

        OnlyKeys(allOf[1], where, "type", "properties");
        (CsType type, bool nullable) = Resolve(result, where + " result", "result");
        bool supported = !nullable && (type.Kind == Kind.Model || (type.Kind == Kind.List && type.Item!.Kind == Kind.Model));
        return supported ? type : throw Fail($"{where}: result must be an object or an array of objects");
    }

    // ---------------------------------------------------------------- emit

    static Writer Header(params string[] usings)
    {
        Writer w = new();
        w.Line("// <auto-generated/>");
        w.Line($"// Generated by tools/generate.cs from the Toss Securities Open API spec {s_version}. Do not edit by hand.");
        w.Line("#nullable enable");
        w.Line("#pragma warning disable CS1591");
        w.Line();
        foreach (string u in usings)
        {
            w.Line($"using {u};");
        }

        if (usings.Length > 0)
        {
            w.Line();
        }

        return w;
    }

    static string EmitModels(List<Model> models)
    {
        Writer w = Header("System", "System.Collections.Generic", "System.Text.Json.Serialization");
        w.Open("namespace TossInvestSharp.Models");
        for (int i = 0; i < models.Count; i++)
        {
            Model m = models[i];
            if (i > 0)
            {
                w.Line();
            }

            w.Open($"public sealed partial class {m.Name}");
            for (int j = 0; j < m.Props.Count; j++)
            {
                Prop p = m.Props[j];
                if (j > 0)
                {
                    w.Line();
                }

                bool nonNull = p.Required && !p.Nullable;
                w.Line($"[JsonPropertyName(\"{p.JsonName}\")]");
                if (nonNull)
                {
                    w.Line("[JsonRequired]");
                }

                string init = nonNull && !p.Type.IsValueType ? " = default!;" : "";
                w.Line($"public {p.Type.Text}{(nonNull ? "" : "?")} {p.CsName} {{ get; set; }}{init}");
            }

            w.Close();
        }

        w.Close();
        return w.ToString();
    }

    static string EmitEnums()
    {
        Writer w = Header("System", "System.Text.Json", "System.Text.Json.Serialization");
        w.Open("namespace TossInvestSharp.Models");
        bool first = true;
        foreach (EnumDef e in s_enums.Values.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (!first)
            {
                w.Line();
            }

            first = false;
            string n = e.Name;
            w.Line($"[JsonConverter(typeof({n}.Converter))]");
            w.Open($"public readonly partial struct {n} : IEquatable<{n}>");
            w.Line("private readonly string? _value;");
            w.Line();
            w.Open($"public {n}(string value)");
            w.Line("_value = value ?? throw new ArgumentNullException(nameof(value));");
            w.Close();
            w.Line();
            w.Line("public string Value => _value ?? \"\";");
            w.Line();
            HashSet<string> members = [];
            foreach (string value in e.Values)
            {
                string member = EnumMemberName(value, $"enum {n}");
                if (member == n || member is "Value" or "Converter" || !members.Add(member))
                {
                    throw Fail($"enum {n}: member name '{member}' for '{value}' collides");
                }

                w.Line($"public static {n} {member} {{ get; }} = new {n}(\"{value}\");");
            }

            w.Line();
            w.Line($"public static bool operator ==({n} left, {n} right) => left.Equals(right);");
            w.Line();
            w.Line($"public static bool operator !=({n} left, {n} right) => !left.Equals(right);");
            w.Line();
            w.Line($"public bool Equals({n} other) => string.Equals(Value, other.Value, StringComparison.Ordinal);");
            w.Line();
            w.Line($"public override bool Equals(object? obj) => obj is {n} other && Equals(other);");
            w.Line();
            w.Line("public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);");
            w.Line();
            w.Line("public override string ToString() => Value;");
            w.Line();
            w.Open($"internal sealed class Converter : JsonConverter<{n}>");
            w.Open($"public override {n} Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)");
            w.Line($"return reader.TokenType == JsonTokenType.String");
            w.Line($"    ? new {n}(reader.GetString()!)");
            w.Line($"    : throw new JsonException(\"Expected a string for {n}.\");");
            w.Close();
            w.Line();
            w.Open($"public override void Write(Utf8JsonWriter writer, {n} value, JsonSerializerOptions options)");
            w.Line("writer.WriteStringValue(value.Value);");
            w.Close();
            w.Close();
            w.Close();
        }

        w.Close();
        return w.ToString();
    }

    static string EmitQuerySupport()
    {
        Writer w = Header("System", "System.Collections.Generic", "System.Globalization", "System.Linq");
        w.Open("namespace TossInvestSharp");
        w.Open("internal static class GeneratedQuery");
        void Overload(string type, string format)
        {
            w.Open($"internal static void Add(List<KeyValuePair<string, string>> query, string name, {type} value)");
            w.Open("if (value != null)");
            w.Line($"query.Add(new KeyValuePair<string, string>(name, {format}));");
            w.Close();
            w.Close();
        }

        Overload("string?", "value");
        w.Line();
        Overload("int?", "value.Value.ToString(CultureInfo.InvariantCulture)");
        w.Line();
        Overload("bool?", "value.Value ? \"true\" : \"false\"");
        w.Line();
        Overload("DateTimeOffset?", "value.Value.ToString(\"yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz\", CultureInfo.InvariantCulture)");
        w.Line();
        Overload("DateTime?", "value.Value.ToString(\"yyyy-MM-dd\", CultureInfo.InvariantCulture)");
        w.Line();
        w.Line("// explode: false arrays are sent as one comma-joined value; an empty array is left out like null.");
        w.Open("internal static void Add(List<KeyValuePair<string, string>> query, string name, IEnumerable<string>? values)");
        w.Line("string? joined = values == null ? null : string.Join(\",\", values);");
        w.Open("if (!string.IsNullOrEmpty(joined))");
        w.Line("query.Add(new KeyValuePair<string, string>(name, joined!));");
        w.Close();
        w.Close();
        w.Close();
        w.Close();
        return w.ToString();
    }

    static string EmitArgumentSupport()
    {
        Writer w = Header("System", "System.Collections.Generic");
        w.Open("namespace TossInvestSharp");
        w.Open("internal static class GeneratedArguments");
        w.Open("internal static void Required(string value, string name)");
        w.Open("if (value == null)");
        w.Line("throw new ArgumentNullException(name);");
        w.Close();
        w.Line();
        w.Open("if (value.Length == 0)");
        w.Line("throw new ArgumentException(\"The value cannot be empty.\", name);");
        w.Close();
        w.Close();
        w.Line();
        w.Line("// System.Uri collapses dot segments, so '.' or '..' would reach another endpoint.");
        w.Open("internal static void PathSegment(string value, string name)");
        w.Line("Required(value, name);");
        w.Line();
        w.Open("if (value == \".\" || value == \"..\")");
        w.Line("throw new ArgumentException(\"A path argument cannot be '.' or '..'.\", name);");
        w.Close();
        w.Close();
        w.Line();
        w.Line("// Takes an enum struct's Value: empty means default(T); null means an optional argument left out.");
        w.Open("internal static void NotDefault(string? value, string name)");
        w.Open("if (value != null && value.Length == 0)");
        w.Line("throw new ArgumentException(\"The value cannot be default.\", name);");
        w.Close();
        w.Close();
        w.Line();
        w.Open("internal static List<string>? Items(IEnumerable<string>? values, string name)");
        w.Open("if (values == null)");
        w.Line("return null;");
        w.Close();
        w.Line();
        w.Line("List<string> list = new List<string>(values);");
        w.Open("foreach (string value in list)");
        w.Open("if (string.IsNullOrEmpty(value))");
        w.Line("throw new ArgumentException(\"The list cannot contain a null, empty or default element.\", name);");
        w.Close();
        w.Close();
        w.Line();
        w.Line("return list;");
        w.Close();
        w.Close();
        w.Close();
        return w.ToString();
    }

    // Hand-written one-line summaries for the group classes and client properties; not taken from the spec.
    static readonly Dictionary<string, string> GroupSummaries = new()
    {
        ["MarketApi"] = "Market data: prices, order book, trades, candles, stock information, rankings, sectors and calendars.",
        ["AccountApi"] = "Accounts, holdings and transaction history.",
        ["OrdersApi"] = "Orders: create, modify, cancel and query orders; buying power, sellable quantity and commissions.",
        ["ConditionalOrdersApi"] = "Conditional orders: create, modify, cancel and query them.",
    };

    static string GroupSummary(string className) =>
        GroupSummaries.TryGetValue(className, out string? summary) ? summary : throw Fail($"{className}: add a summary to the group summary table");

    static string EmitClient()
    {
        Writer w = Header();
        w.Open("namespace TossInvestSharp");
        w.Open("public sealed partial class TossInvestClient");
        foreach ((string _, string className) in Groups)
        {
            w.Line($"private {className}? _{char.ToLowerInvariant(className[0])}{className[1..]};");
        }

        foreach ((string _, string className) in Groups)
        {
            string field = $"_{char.ToLowerInvariant(className[0])}{className[1..]}";
            w.Line();
            w.Line($"/// <summary>{GroupSummary(className)}</summary>");
            w.Line($"public {className} {className[..^3]} => {field} ??= new {className}(Transport);");
        }

        w.Close();
        w.Close();
        return w.ToString();
    }

    static string EmitGroup(string className, List<Operation> ops)
    {
        Writer w = Header(
            "System", "System.Collections.Generic", "System.Linq", "System.Net.Http", "System.Threading",
            "System.Threading.Tasks", "TossInvestSharp.Models");
        w.Open("namespace TossInvestSharp");
        w.Line($"/// <summary>{GroupSummary(className)}</summary>");
        w.Open($"public sealed partial class {className}");
        w.Line("private readonly Internal.TossTransport _transport;");
        w.Line();
        w.Open($"internal {className}(Internal.TossTransport transport)");
        w.Line("_transport = transport;");
        w.Close();
        foreach (Operation op in ops)
        {
            w.Line();
            EmitOperation(w, op);
        }

        w.Close();
        w.Close();
        return w.ToString();
    }

    static void EmitOperation(Writer w, Operation op)
    {
        List<string> sig = [];
        foreach (Param p in op.Params.Where(p => p.Required))
        {
            sig.Add($"{ParamType(p.Type)} {p.CsName}");
        }

        if (op.BodyType != null)
        {
            sig.Add($"{op.BodyType} request");
        }

        foreach (Param p in op.Params.Where(p => !p.Required))
        {
            sig.Add($"{ParamType(p.Type)}? {p.CsName} = null");
        }

        sig.Add("CancellationToken cancellationToken = default");

        string returnType = op.Result == null ? "Task" : $"Task<{op.Result.Text}>";
        string method = char.ToUpperInvariant(op.Method[0]) + op.Method[1..];
        w.Line($"/// <summary>{method.ToUpperInvariant()} {XmlEscape(op.Path)}</summary>");
        w.Open($"public {returnType} {op.Name}({string.Join(", ", sig)})");
        bool checks = false;
        foreach (Param p in op.Params.Where(p => p.Required))
        {
            checks |= EmitCheck(w, p);
        }

        if (op.BodyType != null)
        {
            w.Open("if (request == null)");
            w.Line("throw new ArgumentNullException(nameof(request));");
            w.Close();
            checks = true;
        }

        foreach (Param p in op.Params.Where(p => !p.Required))
        {
            checks |= EmitCheck(w, p);
        }

        if (checks)
        {
            w.Line();
        }

        string path = "\"" + op.Path + "\"";
        foreach (Param p in op.Params.Where(p => p.In == "path"))
        {
            string value = p.Type.Kind == Kind.Enum ? $"{p.CsName}.Value" : p.CsName;
            path = path.Replace("{" + p.WireName + "}", "\" + Uri.EscapeDataString(" + value + ") + \"");
        }

        path = path.Replace(" + \"\"", "");

        List<Param> queryParams = [.. op.Params.Where(p => p.In == "query")];
        if (queryParams.Count > 0)
        {
            w.Line("List<KeyValuePair<string, string>> query = new List<KeyValuePair<string, string>>();");
            foreach (Param p in queryParams)
            {
                string value = p.Type.Kind switch
                {
                    Kind.Enum => p.Required ? $"{p.CsName}.Value" : $"{p.CsName}?.Value",
                    Kind.List when p.Required => throw Fail($"{op.Method} {op.Path} parameter '{p.WireName}': required array parameters are not supported"),
                    Kind.List when p.Type.Item!.Kind == Kind.Enum => $"GeneratedArguments.Items({p.CsName}?.Select(v => v.Value), nameof({p.CsName}))",
                    Kind.List => $"GeneratedArguments.Items({p.CsName}, nameof({p.CsName}))",
                    _ => p.CsName,
                };
                w.Line($"GeneratedQuery.Add(query, \"{p.WireName}\", {value});");
            }
        }

        string generic = op.Result == null ? "" : $"<{op.Result.Text}>";
        string body = op.BodyType != null ? "request" : op.EmptyBody ? "new object()" : "null";
        w.Line($"return _transport.SendAsync{generic}(HttpMethod.{method}, {path}, \"{op.RateLimitGroup}\", "
            + $"{(queryParams.Count > 0 ? "query" : "null")}, {body}, account: {Bool(op.Account)}, "
            + $"nonIdempotent: {Bool(op.NonIdempotent)}, cancellationToken);");
        w.Close();
    }

    // Lists are checked where they are added to the query, so they are enumerated once.
    static bool EmitCheck(Writer w, Param p)
    {
        string value = p.Type.Kind == Kind.Enum ? $"{p.CsName}{(p.Required ? "" : "?")}.Value" : p.CsName;
        string? check = (p.In, p.Type.Kind) switch
        {
            ("path", _) => $"GeneratedArguments.PathSegment({value}, nameof({p.CsName}));",
            (_, Kind.String) when p.Required => $"GeneratedArguments.Required({value}, nameof({p.CsName}));",
            (_, Kind.Enum) => $"GeneratedArguments.NotDefault({value}, nameof({p.CsName}));",
            _ => null,
        };
        if (check != null)
        {
            w.Line(check);
        }

        return check != null;
    }

    static string ParamType(CsType t) => t.Kind == Kind.List ? $"IEnumerable<{t.Item!.Text}>" : t.Text;

    static string Bool(bool b) => b ? "true" : "false";

    static string XmlEscape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // ---------------------------------------------------------------- names and helpers

    static string EnumMemberName(string value, string where)
    {
        if (EnumMemberNames.TryGetValue(value, out string? mapped))
        {
            return mapped;
        }

        if (!Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9_]*$"))
        {
            throw Fail($"{where}: value '{value}' needs an entry in the enum member name table");
        }

        return string.Concat(value.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(part =>
            part.ToUpperInvariant() == part
                ? part[..1] + part[1..].ToLowerInvariant()
                : char.ToUpperInvariant(part[0]) + part[1..]));
    }

    static string Pascal(string name, string where)
    {
        string result = string.Concat(Regex.Split(name, "[^A-Za-z0-9]+")
            .Where(p => p.Length > 0)
            .Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        RequireIdentifier(result, where);
        return result;
    }

    static string Camel(string name, string where)
    {
        string pascal = Pascal(name, where);
        string camel = char.ToLowerInvariant(pascal[0]) + pascal[1..];
        return CSharpKeywords.Contains(camel) ? "@" + camel : camel;
    }

    static void RequireIdentifier(string name, string where)
    {
        if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            throw Fail($"{where}: '{name}' is not a valid C# identifier");
        }
    }

    static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    // Every key must be one of the allowed structural keys or an annotation; anything else is an unhandled rule.
    static void OnlyKeys(JsonElement s, string where, params string[] allowed)
    {
        foreach (JsonProperty p in s.EnumerateObject())
        {
            if (!allowed.Contains(p.Name) && !Annotations.Contains(p.Name))
            {
                throw Fail($"{where}: unsupported schema keyword '{p.Name}'");
            }
        }
    }
}

sealed class Writer
{
    readonly StringBuilder _sb = new();
    int _indent;

    public void Line(string text = "")
    {
        if (text.Length > 0)
        {
            _sb.Append(' ', _indent * 4).Append(text);
        }

        _sb.Append("\r\n");
    }

    public void Open(string head)
    {
        Line(head);
        Line("{");
        _indent++;
    }

    public void Close()
    {
        _indent--;
        Line("}");
    }

    public override string ToString() => _sb.ToString();
}
