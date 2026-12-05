using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AccountManager.Core.Dsh;
using AccountManager.Core.Pi;
using AccountManager.Core.Security;
using AccountManager.Core.Sharing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AccountManager.Core.Hermes;

/// <summary>Manages only the named providers this app wrote into one Hermes profile.</summary>
public sealed class HermesApiSync(BackupService backups, string home, string? executable = null)
{
    private const string OwnerField = "x-dsh-managed";
    private const string OwnerPrefix = "dsh:";
    private const string Collision = "Hermes 已有同名供应商，未覆盖";
    private static readonly Regex ApiId = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z");
    private static readonly Regex EnvSlug = new("[^A-Z0-9]+");
    private static readonly Regex PlainKey = new(@"\A[A-Za-z][A-Za-z0-9_]*-[A-Za-z0-9_-]+\z");
    private readonly string _configPath = Path.Combine(home, "config.yaml");
    private readonly string _envPath = Path.Combine(home, ".env");

    public static string ProviderName(string apiId) => "dsh-" + apiId.ToLowerInvariant();

    public IReadOnlySet<string> ReadManaged()
    {
        var (_, root) = ReadConfigDocument();
        var providers = root["providers"] as JsonObject ?? new();
        return providers.Where(p => Owner(p.Value) is { } id && ProviderName(id) == p.Key)
            .Select(p => Owner(p.Value)!).ToHashSet(StringComparer.Ordinal);
    }

    /// <param name="previous">Local API ids previously shared to this profile. Only these ids can be removed.</param>
    public (IReadOnlyCollection<string> Shared, bool Changed) Sync(IReadOnlyList<SharedApi> apis, IReadOnlyCollection<string> previous)
    {
        if (apis.Count == 0 && previous.Count == 0) return (Array.Empty<string>(), false);
        var (text, root) = ReadConfigDocument();
        var providers = root["providers"] as JsonObject ?? new();
        var legacy = root["custom_providers"] as JsonArray ?? new();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var wanted = new List<(SharedApi Api, string Name, JsonObject Value, bool UpdateConfig)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var api in apis)
        {
            if (!ApiId.IsMatch(api.Id) || api.Models.Count == 0 || string.IsNullOrEmpty(api.Key) || api.Key.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new DshException("Hermes API 需要有效的供应商 ID、模型和单行密钥");
            var name = ProviderName(api.Id);
            var existing = providers[name];
            if (!names.Add(name) || providers.ContainsKey(name) && Owner(existing) != api.Id ||
                providers.Any(p => p.Key != name && (MatchesName(p.Key, name) || MatchesName(Field(p.Value, "name"), name))) ||
                legacy.Any(p => MatchesName(Field(p, "name"), name)))
                throw new DshException(Collision);

            ids.Add(api.Id);
            var envName = KeyEnv(name);
            var value = Definition(api);
            if (Field(existing, "api_key") == Reference(envName)) value["api_key"] = Reference(envName);
            wanted.Add((api, name, value, !JsonNode.DeepEquals(existing, value)));
        }

        var gone = previous.Where(id => !ids.Contains(id) && ApiId.IsMatch(id) && Owner(providers[ProviderName(id)]) == id)
            .Distinct(StringComparer.Ordinal).Select(ProviderName).ToList();
        if (wanted.Count == 0 && gone.Count == 0) return (ids, false);

        var cli = FindCli() ?? throw new DshException("未找到 Hermes 命令 hermes");
        RequirePath(cli, "path", _configPath);
        RequirePath(cli, "env-path", _envPath);
        var env = ReadOptional(_envPath);
        var changes = new List<(SharedApi Api, string Name, JsonObject Value, bool UpdateConfig, bool UpdateKey)>();
        foreach (var item in wanted)
        {
            var variable = KeyEnv(item.Name);
            var hasRef = Field(item.Value, "api_key") == Reference(variable);
            var updateKey = !hasRef || !HasEnv(env, variable) || ReadKey(cli, ConfigKey(item.Name) + ".api_key") != item.Api.Key;
            if (updateKey && HasOtherReference(text, root, variable, hasRef))
                throw new DshException("Hermes 的其他设置也使用此 API 密钥，未覆盖");
            if (updateKey && IsCmdShim(cli) && item.Api.Key.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!', '(', ')']) >= 0)
                throw new DshException("此 API 密钥无法安全传给 Hermes 的 .cmd 启动器，请使用 hermes.exe");
            if (item.UpdateConfig || updateKey) changes.Add((item.Api, item.Name, item.Value, item.UpdateConfig, updateKey));
        }
        if (changes.Count == 0 && gone.Count == 0) return (ids, false);

        backups.Save([], _configPath, text);
        backups.Save([], _envPath, env);
        var cleared = new List<string>();
        foreach (var name in gone)
        {
            var variable = KeyEnv(name);
            if (Field(providers[name], "api_key") == Reference(variable) && HasEnv(env, variable) && !HasOtherReference(text, root, variable, true))
            {
                Run(cli, ["unset", variable]);
                cleared.Add(variable);
            }
            Run(cli, ["unset", ConfigKey(name)]);
        }
        foreach (var item in changes)
        {
            var path = ConfigKey(item.Name);
            if (item.UpdateConfig) Run(cli, ["set", path], item.Value.ToJsonString(), json: true);
            if (item.UpdateKey)
            {
                var variable = KeyEnv(item.Name);
                // The dotted setter coerces bare YAML scalars (e.g. 00123). Route non-token-shaped
                // values through the literal .env setter and set the same reference Hermes uses.
                if (PlainKey.IsMatch(item.Api.Key)) Run(cli, ["set", path + ".api_key", "--"], item.Api.Key);
                else
                {
                    Run(cli, ["set", variable, "--"], item.Api.Key);
                    if (item.Value["api_key"] is null) Run(cli, ["set", path + ".api_key", "--"], Reference(variable));
                }
            }
        }

        var (_, verifiedRoot) = ReadConfigDocument();
        var verified = verifiedRoot["providers"] as JsonObject ?? new();
        var writtenEnv = ReadOptional(_envPath);
        if (gone.Any(verified.ContainsKey) || cleared.Any(v => HasEnv(writtenEnv, v)))
            throw new DshException("Hermes API 移除回读不一致");
        foreach (var item in changes)
        {
            var variable = KeyEnv(item.Name);
            item.Value["api_key"] = Reference(variable);
            if (!JsonNode.DeepEquals(verified[item.Name], item.Value) || !HasEnv(writtenEnv, variable) ||
                ReadKey(cli, ConfigKey(item.Name) + ".api_key") != item.Api.Key)
                throw new DshException("Hermes API 写入回读不一致");
        }
        return (ids, true);
    }

    private static JsonObject Definition(SharedApi api)
    {
        var models = new JsonObject();
        foreach (var model in api.Models) models[model.Id] = new JsonObject();
        return new JsonObject
        {
            [OwnerField] = OwnerPrefix + api.Id,
            ["name"] = api.Name,
            ["api"] = api.BaseUrl,
            ["transport"] = api.UsesResponses ? "codex_responses" : "chat_completions",
            ["default_model"] = api.Models[0].Id,
            ["models"] = models,
        };
    }

    private (string? Text, JsonObject Root) ReadConfigDocument()
    {
        var text = ReadOptional(_configPath);
        var root = text is null ? null : ReadYaml(text);
        if (root is not null and not JsonObject || root?["providers"] is not null and not JsonObject ||
            root?["custom_providers"] is not null and not JsonArray)
            throw new DshException("Hermes 配置格式无法识别，未改动");
        return (text, root as JsonObject ?? new());
    }

    // Read only: Hermes itself is responsible for serializing config.yaml.
    private static JsonNode? ReadYaml(string text)
    {
        var stream = new YamlStream();
        try { stream.Load(new StringReader(text)); }
        catch (YamlException) { throw new DshException("Hermes 配置格式无法识别，未改动"); }
        if (stream.Documents.Count > 1) throw new DshException("Hermes 配置包含多个 YAML 文档，未改动");
        var remaining = 100_000; // Aliases form a graph; bound expansion into a JSON tree.
        return stream.Documents.Count == 0 ? null : ConvertNode(stream.Documents[0].RootNode, 0);

        JsonNode? ConvertNode(YamlNode node, int depth)
        {
            if (depth > 64 || --remaining < 0) throw new DshException("Hermes 配置展开后过大或嵌套过深，未改动");
            switch (node)
            {
                case YamlMappingNode map:
                    var obj = new JsonObject();
                    foreach (var (key, value) in map.Children)
                    {
                        if (key is not YamlScalarNode { Value: { } name } scalarKey)
                            throw new DshException("Hermes 配置含非标量键，未改动");
                        if (name == "<<" && (scalarKey.Style == ScalarStyle.Plain || scalarKey.Tag == "tag:yaml.org,2002:merge"))
                        {
                            var merged = ConvertNode(value, depth + 1);
                            if (merged is JsonArray maps)
                                foreach (var source in maps) Inherit(source);
                            else Inherit(merged);
                        }
                        else obj[name] = ConvertNode(value, depth + 1);
                    }
                    return obj;

                    void Inherit(JsonNode? source)
                    {
                        if (source is not JsonObject fields) throw new DshException("Hermes 配置的 YAML 合并项不是映射，未改动");
                        // Move inherited nodes instead of expanding them a second time.
                        foreach (var (name, child) in fields.ToArray())
                            if (!obj.ContainsKey(name)) { fields.Remove(name); obj.Add(name, child); }
                    }
                case YamlSequenceNode seq:
                    var items = new JsonArray();
                    foreach (var child in seq.Children) items.Add(ConvertNode(child, depth + 1));
                    return items;
                case YamlScalarNode scalar:
                    return scalar.Tag == "tag:yaml.org,2002:null" ||
                        scalar.Tag.IsEmpty && scalar.Style == ScalarStyle.Plain &&
                        scalar.Value is null or "" or "~" or "null" or "Null" or "NULL"
                        ? null : JsonValue.Create(scalar.Value);
                default:
                    throw new DshException("Hermes 配置含未解析的 YAML 引用，未改动");
            }
        }
    }

    private static string? ReadOptional(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string? Field(JsonNode? node, string key) => node is JsonObject obj && obj[key] is JsonValue value &&
        value.TryGetValue<string>(out var text) ? text : null;
    private static string? Owner(JsonNode? node) => Field(node, OwnerField) is { } owner && owner.StartsWith(OwnerPrefix, StringComparison.Ordinal) &&
        ApiId.IsMatch(owner[OwnerPrefix.Length..]) ? owner[OwnerPrefix.Length..] : null;
    private static bool MatchesName(string? value, string name)
    {
        if (value is null) return false;
        var normalized = value.Trim().ToLowerInvariant().Replace(' ', '-');
        return normalized == name || normalized == "custom:" + name;
    }

    private static string ConfigKey(string name) => "providers." + name.Replace(".", "\\.", StringComparison.Ordinal);
    private static string KeyEnv(string name) => $"HERMES_PROVIDER_{EnvSlug.Replace(name.ToUpperInvariant(), "_").Trim('_')}_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 4))}_API_KEY";
    private static string Reference(string variable) => "${" + variable + "}";
    private static bool HasEnv(string? text, string variable)
    {
        if (text is null) return false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var binding = line.TrimStart();
            if (binding.StartsWith("export ", StringComparison.Ordinal)) binding = binding[7..].TrimStart();
            var delimiter = binding.IndexOf('=');
            if (delimiter >= 0 && binding[..delimiter].TrimEnd().SequenceEqual(variable)) return true;
        }
        return false;
    }

    // Preserve variables the user also references elsewhere, even outside Hermes's provider blocks.
    private static bool HasOtherReference(string? text, JsonObject root, string variable, bool ownReference)
    {
        if (text is null) return false;
        var first = text.IndexOf(variable, StringComparison.Ordinal);
        if (first >= 0 && (!ownReference || first != text.LastIndexOf(variable, StringComparison.Ordinal))) return true;
        // An alias can reuse the key without repeating its variable name in the source.
        var allowed = ownReference ? 1 : 0;
        return UsesAnother(root);

        bool UsesAnother(JsonNode? node) => node switch
        {
            JsonObject obj => obj.Any(p => UsesAnother(p.Value)),
            JsonArray array => array.Any(UsesAnother),
            JsonValue value => value.TryGetValue<string>(out var s) && s.Contains(variable, StringComparison.Ordinal) && --allowed < 0,
            _ => false
        };
    }

    private string? ReadKey(string cli, string path)
    {
        try { return JsonNode.Parse(Run(cli, ["get", path, "--json", "--raw"])) is JsonValue value &&
            value.TryGetValue<string>(out var key) ? key : null; }
        catch (JsonException) { throw new DshException("Hermes API 密钥回读格式无法识别"); }
    }

    private string? FindCli()
    {
        if (executable is not null) return executable;
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new[] { Path.Combine(user, ".local", "bin") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        var names = OperatingSystem.IsWindows() ? new[] { "hermes.exe", "hermes.cmd" } : new[] { "hermes" };
        return dirs.Where(Path.IsPathFullyQualified).SelectMany(dir => names.Select(name => Path.Combine(dir, name))).FirstOrDefault(File.Exists);
    }

    private void RequirePath(string cli, string command, string expected)
    {
        var actual = Run(cli, [command], timeoutMs: 90000);
        if (!Path.IsPathFullyQualified(actual) || !string.Equals(Path.GetFullPath(actual), expected,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new DshException("Hermes 命令未使用所选主目录，未改动");
    }

    private static bool IsCmdShim(string cli) => OperatingSystem.IsWindows() && cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);

    private string Run(string cli, string[] args, string? value = null, bool json = false, int timeoutMs = 20000)
    {
        var shim = IsCmdShim(cli);
        var start = new ProcessStartInfo(shim ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : cli)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        start.Environment["HERMES_HOME"] = home;
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        if (shim)
        {
            var command = $"\"{cli}\" config {string.Join(' ', args)}";
            if (value is not null)
                command += " " + (json ? OmpStore.QuoteCmdShimJson(value) : $"\"{value}{new string('\\', value.Length - value.TrimEnd('\\').Length)}\"");
            start.Environment["HERMES_MANAGER_COMMAND"] = command;
            start.Arguments = "/d /v:off /s /c %HERMES_MANAGER_COMMAND%";
        }
        else
        {
            start.ArgumentList.Add("config");
            foreach (var arg in args) start.ArgumentList.Add(arg);
            if (value is not null) start.ArgumentList.Add(value);
        }
        using var process = Process.Start(start) ?? throw new DshException("无法启动 Hermes 命令");
        process.StandardInput.Close();
        // Hermes may echo the value on either stream. Never surface its output in failures.
        var output = args[0] is "path" or "env-path" or "get" ? process.StandardOutput.ReadToEndAsync() : null;
        var drain = output is null ? process.StandardOutput.BaseStream.CopyToAsync(Stream.Null) : output;
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        if (!process.WaitForExit(timeoutMs)) { process.Kill(true); throw new DshException("Hermes 命令超时"); }
        Task.WhenAll(drain, errors).GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new DshException("Hermes 配置命令失败，请确认本地版本支持此操作");
        return output?.Result.Trim() ?? "";
    }
}
