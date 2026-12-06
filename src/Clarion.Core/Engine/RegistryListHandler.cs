using Clarion.Core.Abstractions;
using Clarion.Core.Model;

namespace Clarion.Core.Engine;

/// <summary>
/// Sets or removes one entry of a text value that holds a list of Name=Value entries. The undo touches only that entry: its old value,
/// or its removal when it was not there. Entries that Windows Settings writes later, such as Auto HDR, stay when a setting is reverted.
/// </summary>
public sealed class RegistryListHandler(IRegistryStore store) : IOperationHandler
{
    public bool Handles(Operation op) => op is SetRegistryListEntry or RemoveRegistryListEntry;

    public bool IsApplicable(Operation op) => true;

    public bool IsSatisfied(Operation op)
    {
        switch (op)
        {
            case SetRegistryListEntry entry:
                var now = store.Read(entry.Target);
                return now.Exists && now.Data is { Kind: RegistryKind.String } data
                       && string.Equals(RegistryList.Get(data.Value, entry.Key), entry.Value, StringComparison.OrdinalIgnoreCase);
            case RemoveRegistryListEntry remove:
                var current = store.Read(remove.Target);
                return !current.Exists || current.Data is not { Kind: RegistryKind.String } text || RegistryList.Get(text.Value, remove.Key) is null;
            default:
                return false;
        }
    }

    public Operation CaptureUndo(Operation op)
    {
        var (target, key) = op switch
        {
            SetRegistryListEntry s => (s.Target, s.Key),
            RemoveRegistryListEntry r => (r.Target, r.Key),
            _ => throw new InvalidOperationException("Not a registry list operation"),
        };
        var prior = store.Read(target);
        if (!prior.Exists) return new RemoveRegistryListEntry(target, key, prior.DeepestExistingKey);
        if (prior.Data is not { Kind: RegistryKind.String } data)
            throw new NotSupportedException($"{target.Name} holds a kind of value that .Clarion cannot put back, so it was left as it is.");
        return RegistryList.Get(data.Value, key) is { } old
            ? new SetRegistryListEntry(target, key, old)
            : new RemoveRegistryListEntry(target, key);
    }

    public void Execute(Operation op)
    {
        switch (op)
        {
            case SetRegistryListEntry entry:
                {
                    var now = store.Read(entry.Target);
                    if (now.Exists && now.Data is not { Kind: RegistryKind.String })
                        throw new NotSupportedException($"{entry.Target.Name} holds a kind of value that .Clarion cannot change safely, so it was left as it is.");
                    var text = RegistryList.Set(now.Data?.Value, entry.Key, entry.Value);
                    store.Write(entry.Target, new RegistryData(RegistryKind.String, text));
                    break;
                }
            case RemoveRegistryListEntry remove:
                {
                    var now = store.Read(remove.Target);
                    if (!now.Exists || now.Data is not { Kind: RegistryKind.String } data) return;
                    var text = RegistryList.Remove(data.Value, remove.Key);
                    if (text.Length > 0)
                    {
                        store.Write(remove.Target, new RegistryData(RegistryKind.String, text));
                        return;
                    }
                    // Nothing else was written into a value Clarion made, so the value and the keys made for it go.
                    store.DeleteValue(remove.Target);
                    if (remove.PruneTo is not null) store.PruneEmptyKeys(remove.Target, remove.PruneTo);
                    break;
                }
        }
    }
}
