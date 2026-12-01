using System.Globalization;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.UI.Tables;
using RQ.Domain;

namespace RQ.UI;

/// <summary>A container picked in a <see cref="DalamudContainerPicker"/>: a character's bags (no retainer) or one of its retainers.</summary>
internal readonly record struct ContainerPick(OwnerScope Character, ulong? Retainer);

/// <summary>Quartermaster's containers as <see cref="DalamudContainerPicker"/> choices, and its agent-bridge registrations.</summary>
internal static class ContainerPicks
{
    /// <summary>A pick that names no container, such as "any retainer": it shows no free slots.</summary>
    internal const string AnyKey = "any";

    internal static string Key(ulong? retainer) => retainer?.ToString(CultureInfo.InvariantCulture) ?? "bags";

    internal static string GroupKey(OwnerScope character) =>
        character.LocalContentId?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    internal static DalamudContainerChoice<ContainerPick> Choice(OwnerScope character, CourierContainer container) =>
        new(Key(container.Retainer), container.Name, new ContainerPick(character, container.Retainer))
        {
            Capacity = container.Capacity,
            Free = container.Free,
            Has = container.Has,
            Contents = container.Contents,
        };

    internal static DalamudContainerGroup<ContainerPick> Group(OwnerScope character, IEnumerable<CourierContainer> containers) =>
        new(GroupKey(character), CourierSession.CharacterLabel(character), containers.Select(container => Choice(character, container)).ToArray());

    /// <summary>
    /// Registers every picker control under <paramref name="ids"/>: a character as <c>.character.{id}</c>, a container as
    /// <c>.container.{character}.{retainer|bags}</c> and the add button as <c>.add</c>.
    /// </summary>
    /// <param name="registry">The agent bridge's registry; nothing is registered when null.</param>
    /// <param name="ids">The control ID prefix.</param>
    /// <param name="addDescription">What the add button does with the highlighted container.</param>
    internal static DalamudContainerPickerControls<ContainerPick>? Controls(
        AgentBridgeUiReviewRegistry? registry,
        string ids,
        Func<DalamudContainerChoice<ContainerPick>, string> addDescription)
    {
        if (registry is null)
            return null;
        return new()
        {
            Group = (group, shown, show) => registry.RegisterLastSelectable($"{ids}.character.{group.Key}",
                $"Show the containers of {group.Label}", true, shown, show, shown ? "Selected" : "Available"),
            Container = (container, highlighted, highlight) => registry.RegisterLastSelectable(
                $"{ids}.container.{GroupKey(container.Value.Character)}.{container.Key}",
                $"Highlight {Label(container)}",
                true,
                highlighted,
                highlight,
                container.Capacity <= 0 ? null : container.Free is { } free ? DalamudFreeSlots.Text(free) : "Not observed"),
            Add = (container, add) => registry.RegisterLastButton($"{ids}.add", addDescription(container), true, add, Label(container)),
        };
    }

    /// <summary>"Character · Container", as the bridge and descriptions name a pick.</summary>
    internal static string Label(DalamudContainerChoice<ContainerPick> container) =>
        $"{container.Value.Character.CharacterName} · {container.Label}";
}
