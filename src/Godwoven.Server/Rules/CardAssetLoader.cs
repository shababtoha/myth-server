using System.Collections;
using System.Globalization;
using System.Reflection;
using Godwoven.UI.Battle;
using UnityEngine;
using YamlDotNet.Serialization;

namespace Godwoven.Server.Rules;

/// <summary>
/// Loads Unity YAML <see cref="ScriptableObject"/> assets the way the client's
/// headless tests do, from an explicit content root rather than a Unity project.
/// </summary>
public sealed class CardAssetLoader
{
    readonly Dictionary<string, string> _guidToPath;
    readonly Dictionary<string, object> _cache = new(StringComparer.OrdinalIgnoreCase);
    readonly IDeserializer _yaml = new DeserializerBuilder().WithAttemptingUnquotedStringTypeDeserialization().Build();

    public CardAssetLoader(string contentRoot)
    {
        ContentRoot = contentRoot;
        _guidToPath = IndexMetas(contentRoot);
    }

    public string ContentRoot { get; }

    public static string FindContentRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                foreach (var relative in new[]
                {
                    Path.Combine("content", "Assets", "Godwoven"),
                    Path.Combine("vendor", "godwoven", "content", "Assets", "Godwoven")
                })
                {
                    var candidate = Path.Combine(dir.FullName, relative);
                    if (File.Exists(Path.Combine(candidate, "Resources", "Battle", "BattleCardCatalog.asset")))
                        return candidate;
                }
                dir = dir.Parent;
            }
        }
        throw new InvalidOperationException(
            "Battle card content was not found. Run scripts/sync-rules to copy Assets/Godwoven/Cards and the battle catalog.");
    }

    public BattleCardCatalog LoadCatalog()
    {
        var path = Path.Combine(ContentRoot, "Resources", "Battle", "BattleCardCatalog.asset");
        return (BattleCardCatalog)Load(path);
    }

    public IEnumerable<string> CardAssetPaths() =>
        Directory.EnumerateFiles(Path.Combine(ContentRoot, "Cards"), "*.asset", SearchOption.AllDirectories);

    public object Load(string path)
    {
        var full = Path.GetFullPath(path);
        if (_cache.TryGetValue(full, out var cached)) return cached;
        var text = Normalize(File.ReadAllText(full));
        var parsed = _yaml.Deserialize<object>(text);
        if (parsed is not IDictionary root || !TryGet(root, "MonoBehaviour", out var body) || body is not IDictionary fields)
            throw new InvalidOperationException($"Unity asset has no MonoBehaviour body: {path}");
        var type = typeof(object);
        if (TryGet(fields, "m_EditorClassIdentifier", out var identifier) && identifier != null)
            type = ResolveType(identifier.ToString() ?? "");
        var instance = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException($"Could not construct {type.FullName}.");
        _cache[full] = instance;
        Apply(instance, fields);
        return instance;
    }

    void Apply(object target, IDictionary yaml)
    {
        foreach (DictionaryEntry entry in yaml)
        {
            var key = entry.Key?.ToString() ?? "";
            if (key.StartsWith("m_", StringComparison.Ordinal) || key == "serializedVersion") continue;
            var field = target.GetType().GetField(key, BindingFlags.Instance | BindingFlags.Public);
            if (field == null) continue;
            field.SetValue(target, ConvertValue(field.FieldType, entry.Value, field.GetValue(target)));
        }
    }

    object? ConvertValue(Type type, object? value, object? current)
    {
        if (value == null) return type.IsValueType ? Activator.CreateInstance(type) : null;
        if (value is IDictionary map)
        {
            if (TryGet(map, "fileID", out var fileId)) return ResolveReference(type, map, fileId);
            var nested = current;
            if (nested == null || type.IsValueType) nested = Activator.CreateInstance(type);
            Apply(nested!, map);
            return nested;
        }
        if (value is IList list && type.IsArray)
        {
            var element = type.GetElementType()!;
            var array = Array.CreateInstance(element, list.Count);
            for (var i = 0; i < list.Count; i++)
                array.SetValue(ConvertValue(element, list[i], null), i);
            return array;
        }
        if (type == typeof(string)) return System.Convert.ToString(value, CultureInfo.InvariantCulture);
        if (type == typeof(bool)) return ToBool(value);
        if (type.IsEnum) return Enum.ToObject(type, ToInt64(value));
        if (type == typeof(int)) return (int)ToInt64(value);
        if (type == typeof(long)) return ToInt64(value);
        if (type == typeof(float)) return System.Convert.ToSingle(value, CultureInfo.InvariantCulture);
        if (type == typeof(double)) return System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (type.IsInstanceOfType(value)) return value;
        throw new InvalidOperationException($"Cannot assign {value.GetType().Name} to {type.Name}.");
    }

    object? ResolveReference(Type type, IDictionary map, object? fileId)
    {
        if (fileId == null || ToInt64(fileId) == 0) return null;
        TryGet(map, "guid", out var guid);
        if (type == typeof(Sprite) || !typeof(ScriptableObject).IsAssignableFrom(type))
            return type == typeof(Sprite) ? Sprite.Present : null;
        return LoadGuid(guid?.ToString(), type);
    }

    object? LoadGuid(string? guid, Type requested)
    {
        if (string.IsNullOrEmpty(guid) || !_guidToPath.TryGetValue(guid, out var path) || !File.Exists(path))
            return requested == typeof(Sprite) ? Sprite.Present : null;
        if (!Path.GetExtension(path).Equals(".asset", StringComparison.OrdinalIgnoreCase))
            return requested == typeof(Sprite) ? Sprite.Present : null;
        return Load(path);
    }

    static Type ResolveType(string identifier)
    {
        var split = identifier.LastIndexOf("::", StringComparison.Ordinal);
        var name = split >= 0 ? identifier[(split + 2)..] : identifier;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var type = assembly.GetType(name);
            if (type != null) return type;
        }
        throw new InvalidOperationException($"No compiled type for Unity class '{identifier}'.");
    }

    static Dictionary<string, string> IndexMetas(string root)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in Directory.EnumerateFiles(root, "*.meta", SearchOption.AllDirectories))
        {
            var asset = meta[..^5];
            if (!File.Exists(asset)) continue;
            foreach (var line in File.ReadLines(meta))
            {
                if (!line.StartsWith("guid:", StringComparison.Ordinal)) continue;
                index[line["guid:".Length..].Trim()] = asset;
                break;
            }
        }
        return index;
    }

    static string Normalize(string yaml)
    {
        var lines = yaml.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            if (line.StartsWith('%')) continue;
            kept.Add(line.StartsWith("---", StringComparison.Ordinal) ? "---" : line);
        }
        return string.Join('\n', kept);
    }

    static bool TryGet(IDictionary map, string key, out object? value)
    {
        foreach (DictionaryEntry entry in map)
        {
            if (string.Equals(entry.Key?.ToString(), key, StringComparison.Ordinal))
            {
                value = entry.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    static long ToInt64(object value)
    {
        if (value is string text) return long.Parse(text, CultureInfo.InvariantCulture);
        return System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    static bool ToBool(object value)
    {
        if (value is bool bit) return bit;
        if (value is string text) return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase);
        return ToInt64(value) != 0;
    }
}
