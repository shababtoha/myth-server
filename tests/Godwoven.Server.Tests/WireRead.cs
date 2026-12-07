using System.Text.Json;

namespace Godwoven.Server.Tests;

static class WireRead
{
    public static string? String(JsonElement? node, string name)
    {
        if (node is not { } element || element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }

    public static bool Bool(JsonElement? node, string name)
    {
        if (node is not { } element || element.ValueKind != JsonValueKind.Object) return false;
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }

    public static long Long(JsonElement? node, string name)
    {
        if (node is not { } element || element.ValueKind != JsonValueKind.Object) return 0;
        if (!element.TryGetProperty(name, out var value)) return 0;
        return value.TryGetInt64(out var number) ? number : 0;
    }
}
