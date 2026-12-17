using System.Reflection;
using System.Text.Json;
using Arch.Core;

namespace Sundex.ECS;

/// <summary>
///     Registry mapping stable component type IDs (such as <c>"forest.campfire"</c>) to their generated
///     <see cref="ComponentSchema" /> descriptors and reflection-free Arch attach/serialize delegates.
/// </summary>
public sealed class ComponentRegistry
{
    private readonly Dictionary<string, ComponentRegistration> _byTypeId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _sourceKeys = new(StringComparer.Ordinal);

    /// <summary>Registers every component registration exposed by <paramref name="provider" />.</summary>
    public void RegisterProvider(ISundexComponentProvider provider, string? sourceKey = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        List<string>? tracked = null;
        if (!string.IsNullOrEmpty(sourceKey))
        {
            if (!_sourceKeys.TryGetValue(sourceKey, out tracked))
            {
                tracked = [];
                _sourceKeys[sourceKey] = tracked;
            }
        }

        foreach (var reg in provider.GetRegistrations())
        {
            _byTypeId[reg.Schema.TypeId] = reg;
            tracked?.Add(reg.Schema.TypeId);
        }
    }

    /// <summary>Discovers all <see cref="SundexComponentProviderAttribute" /> entries on <paramref name="assembly" /> and registers them.</summary>
    public int RegisterAssembly(Assembly assembly, string? sourceKey = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var count = 0;
        var key = sourceKey ?? assembly.FullName ?? assembly.GetName().Name ?? Guid.NewGuid().ToString("N");
        foreach (var attr in assembly.GetCustomAttributes<SundexComponentProviderAttribute>())
        {
            if (Activator.CreateInstance(attr.ProviderType) is ISundexComponentProvider provider)
            {
                RegisterProvider(provider, key);
                count += provider.GetRegistrations().Count;
            }
        }
        return count;
    }

    /// <summary>Removes all registrations associated with <paramref name="sourceKey" /> (used when unloading a plugin assembly).</summary>
    public void UnregisterSource(string sourceKey)
    {
        if (!_sourceKeys.Remove(sourceKey, out var typeIds)) return;
        foreach (var typeId in typeIds)
            _byTypeId.Remove(typeId);
    }

    /// <summary>Registers the standard built-in engine components that can be authored in the editor.</summary>
    public void RegisterBuiltIns() => RegisterProvider(BuiltInComponentProvider.Instance, sourceKey: "__sundex_builtins__");

    public bool Contains(string typeId) => _byTypeId.ContainsKey(typeId);

    public bool TryGet(string typeId, out ComponentRegistration registration) =>
        _byTypeId.TryGetValue(typeId, out registration!);

    public ComponentSchema? GetSchema(string typeId) =>
        _byTypeId.TryGetValue(typeId, out var reg) ? reg.Schema : null;

    public IReadOnlyCollection<ComponentRegistration> Registrations => _byTypeId.Values;

    /// <summary>Returns all registered schemas sorted by category then display name.</summary>
    public IReadOnlyList<ComponentSchema> GetSortedSchemas() =>
        _byTypeId.Values
            .Select(r => r.Schema)
            .OrderBy(s => s.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>Attaches or updates the component identified by <paramref name="typeId" /> on <paramref name="entity" /> from JSON.</summary>
    public bool AttachFromJson(World world, Entity entity, string typeId, JsonElement data)
    {
        if (!_byTypeId.TryGetValue(typeId, out var reg)) return false;
        reg.AttachFromJson(world, entity, data);
        return true;
    }

    /// <summary>Serializes the component identified by <paramref name="typeId" /> from <paramref name="entity" />, or null if absent/unregistered.</summary>
    public JsonElement? SerializeFromEntity(World world, Entity entity, string typeId) =>
        _byTypeId.TryGetValue(typeId, out var reg) ? reg.SerializeFromEntity(world, entity) : null;

    /// <summary>Removes the component identified by <paramref name="typeId" /> from <paramref name="entity" /> if present.</summary>
    public bool RemoveFromEntity(World world, Entity entity, string typeId)
    {
        if (!_byTypeId.TryGetValue(typeId, out var reg)) return false;
        reg.RemoveFromEntity(world, entity);
        return true;
    }

    /// <summary>Creates a fresh default JSON payload for <paramref name="typeId" />, or an empty JSON object if unknown.</summary>
    public JsonElement CreateDefaultJson(string typeId)
    {
        if (_byTypeId.TryGetValue(typeId, out var reg))
            return reg.CreateDefaultJson();
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }
}
