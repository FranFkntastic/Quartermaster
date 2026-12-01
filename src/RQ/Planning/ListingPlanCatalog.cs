using Franthropy.FFXIV.Filtering;
using RQ.Domain;

namespace RQ.Planning;

public sealed class ListingPlanDraft
{
    public const string DefaultPlanName = "Default";

    public Guid PlanId { get; init; }
    public long SourceRevision { get; set; }
    public bool IsNew { get; init; }
    /// <summary>The plan's name; used when a new plan is first saved.</summary>
    public string Name { get; set; } = DefaultPlanName;
    public OwnerScope Owner { get; init; } = new();
    public List<ListingPlanAssignment> Assignments { get; set; } = [];
    public List<ListingPlanAssignment> BaselineAssignments { get; set; } = [];
    public List<ListingReserveRule> Reserves { get; set; } = [];
    public List<ListingReserveRule> BaselineReserves { get; set; } = [];
    public List<OwnerScope> ScopeCharacters { get; set; } = [];
    public List<OwnerScope> BaselineScopeCharacters { get; set; } = [];
    /// <summary>The plan's default terracing (null is Flat); one plan-level value for dirty tracking and merges.</summary>
    public PriceTerraceSpec? DefaultTerrace { get; set; }
    public PriceTerraceSpec? BaselineDefaultTerrace { get; set; }
    /// <summary>Per-item terracing overrides; one plan-level value for dirty tracking and merges.</summary>
    public List<ListingItemTerraceOverride> ItemTerraces { get; set; } = [];
    public List<ListingItemTerraceOverride> BaselineItemTerraces { get; set; } = [];
    public IReadOnlyList<ulong> IncompleteListingRetainerIds { get; init; } = [];
}

/// <summary>A validation or merge issue. <paramref name="AssignmentId"/> holds the assignment or reserve rule id.</summary>
public sealed record ListingPlanValidationIssue(Guid? AssignmentId, string Field, string Message);

public sealed class ListingPlanValidationException(IReadOnlyList<ListingPlanValidationIssue> issues,
    IReadOnlyList<ListingPlanAssignment>? candidate = null,
    IReadOnlyList<ListingPlanAssignment>? canonicalAssignments = null, long canonicalRevision = 0,
    IReadOnlyList<ListingReserveRule>? candidateReserves = null,
    IReadOnlyList<ListingReserveRule>? canonicalReserves = null)
    : InvalidOperationException(issues.FirstOrDefault()?.Message ?? "The Listing Plan is invalid.")
{
    public IReadOnlyList<ListingPlanValidationIssue> Issues { get; } = issues;
    public IReadOnlyList<ListingPlanAssignment>? Candidate { get; } = candidate;
    public IReadOnlyList<ListingPlanAssignment>? CanonicalAssignments { get; } = canonicalAssignments;
    public long CanonicalRevision { get; } = canonicalRevision;
    public IReadOnlyList<ListingReserveRule>? CandidateReserves { get; } = candidateReserves;
    public IReadOnlyList<ListingReserveRule>? CanonicalReserves { get; } = canonicalReserves;
}

public sealed class ListingPlanConflictException(
    IReadOnlyList<ListingPlanValidationIssue> conflicts,
    IReadOnlyList<ListingPlanAssignment> rebasedAssignments,
    IReadOnlyList<ListingPlanAssignment> canonicalAssignments, long canonicalRevision,
    IReadOnlyList<ListingReserveRule>? rebasedReserves = null,
    IReadOnlyList<ListingReserveRule>? canonicalReserves = null)
    : InvalidOperationException("The Listing Plan changed while this draft was open. Conflicting fields remain in the draft for review.")
{
    public IReadOnlyList<ListingPlanValidationIssue> Conflicts { get; } = conflicts;
    public IReadOnlyList<ListingPlanAssignment> RebasedAssignments { get; } = rebasedAssignments;
    public IReadOnlyList<ListingPlanAssignment> CanonicalAssignments { get; } = canonicalAssignments;
    public long CanonicalRevision { get; } = canonicalRevision;
    public IReadOnlyList<ListingReserveRule> RebasedReserves { get; } = rebasedReserves ?? [];
    public IReadOnlyList<ListingReserveRule> CanonicalReserves { get; } = canonicalReserves ?? [];
}

public static class ListingPlanCatalog
{
    public const int MaxNameLength = 64;

    /// <summary>
    /// True when <paramref name="character"/> owns the plan, lists on it, or is in its scope. A multi-character plan is
    /// visible and editable from each of its characters; a single-character plan only from its owner.
    /// </summary>
    public static bool Participates(ListingPlan plan, OwnerScope character) =>
        plan.Owner.Matches(character) || SameCharacter(plan.Owner, character) ||
        plan.Assignments.Any(assignment => SameCharacter(assignment.EffectiveOwner(plan.Owner), character)) ||
        plan.ScopeCharacters.Any(source => SameCharacter(source, character));

    /// <summary>Every Listing Plan the character participates in, by name (case-insensitive) then id.</summary>
    public static IReadOnlyList<ListingPlan> OwnerPlans(QuartermasterState state, OwnerScope owner) =>
        state.ListingPlans.Where(plan => Participates(plan, owner))
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(plan => plan.Id)
            .ToArray();

    public static ListingPlan? FindPlan(QuartermasterState state, OwnerScope owner, Guid planId) =>
        state.ListingPlans.FirstOrDefault(plan => plan.Id == planId && Participates(plan, owner));

    /// <summary>The owner's first plan by name, or null when it has none.</summary>
    public static ListingPlan? DefaultPlan(QuartermasterState state, OwnerScope owner) =>
        OwnerPlans(state, owner).FirstOrDefault();

    /// <summary>The selected plan when it still exists for the owner, else the owner's default plan.</summary>
    public static ListingPlan? SelectedOrDefault(QuartermasterState state, OwnerScope owner, Guid? selectedPlanId) =>
        (selectedPlanId is { } id ? FindPlan(state, owner, id) : null) ?? DefaultPlan(state, owner);

    /// <summary>Why a plan name is unusable for the owner, or null. <paramref name="exceptPlanId"/> is the plan being renamed.</summary>
    public static string? NameIssue(QuartermasterState state, OwnerScope owner, string? name, Guid? exceptPlanId = null)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return "Name the plan.";
        if (trimmed.Length > MaxNameLength)
            return $"Plan names are at most {MaxNameLength} characters.";
        // Unique among the plans each affected character sees: the caller's, and a renamed plan's own characters.
        var characters = new List<OwnerScope> { owner };
        if (exceptPlanId is { } id && state.ListingPlans.FirstOrDefault(plan => plan.Id == id) is { } renamed)
            characters.AddRange(ListingPlanCharacters(renamed));
        return state.ListingPlans.Any(plan => characters.Any(character => Participates(plan, character)) && plan.Id != exceptPlanId &&
                                              string.Equals(plan.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            ? $"Another Listing Plan is already named \"{trimmed}\"."
            : null;
    }

    /// <summary>A name not yet used by the owner: <paramref name="baseName"/>, else "baseName 2", "baseName 3", ...</summary>
    public static string UniqueName(QuartermasterState state, OwnerScope owner, string baseName)
    {
        var root = string.IsNullOrWhiteSpace(baseName) ? ListingPlanDraft.DefaultPlanName : baseName.Trim();
        if (NameIssue(state, owner, root) is null)
            return root;
        for (var n = 2; ; n++)
        {
            var candidate = $"{root} {n}";
            if (NameIssue(state, owner, candidate) is null)
                return candidate;
        }
    }

    /// <summary>Creates an empty named plan for the owner (with <paramref name="planId"/> when given).</summary>
    public static ListingPlan CreatePlan(QuartermasterState state, OwnerScope owner, string name, DateTime nowUtc, Guid? planId = null)
    {
        if (!owner.HasStableIdentity)
            throw new InvalidOperationException("Listing Plans require stable owner identity.");
        if (NameIssue(state, owner, name) is { } issue)
            throw new InvalidOperationException(issue);
        if (planId is { } id && state.ListingPlans.Any(existing => existing.Id == id))
            throw new InvalidOperationException("This Listing Plan was already saved.");
        var plan = new ListingPlan { Id = planId ?? Guid.NewGuid(), Owner = owner with { }, Name = name.Trim(), UpdatedAtUtc = nowUtc };
        state.ListingPlans.Add(plan);
        state.Schema = "gooseworks-quartermaster-state/v5";
        return plan;
    }

    /// <summary>
    /// Renames a plan. The revision is unchanged: a name is not listing intent, so an open draft and a running
    /// Market Run of the plan stay valid.
    /// </summary>
    public static ListingPlan RenamePlan(QuartermasterState state, OwnerScope owner, Guid planId, string name, DateTime nowUtc)
    {
        var plan = FindPlan(state, owner, planId) ?? throw new InvalidOperationException("That Listing Plan no longer exists.");
        if (NameIssue(state, owner, name, planId) is { } issue)
            throw new InvalidOperationException(issue);
        if (plan.Name == name.Trim())
            return plan;
        plan.Name = name.Trim();
        plan.UpdatedAtUtc = nowUtc;
        return plan;
    }

    /// <summary>Copies a plan's assignments and reserves (new identities) under "Name (copy)", "Name (copy 2)", ...</summary>
    public static ListingPlan DuplicatePlan(QuartermasterState state, OwnerScope owner, Guid sourcePlanId, DateTime nowUtc)
    {
        var source = FindPlan(state, owner, sourcePlanId) ?? throw new InvalidOperationException("That Listing Plan no longer exists.");
        var baseName = string.IsNullOrWhiteSpace(source.Name) ? "Default" : source.Name.Trim();
        var existingNames = OwnerPlans(state, owner)
            .Select(existing => existing.Name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string Candidate(string suffix)
        {
            var room = Math.Max(0, MaxNameLength - suffix.Length);
            var prefix = baseName.Length > room ? baseName[..room].TrimEnd() : baseName;
            return $"{prefix}{suffix}".Trim();
        }
        var name = Candidate(" (copy)");
        for (var n = 2; existingNames.Contains(name); n++)
            name = Candidate($" (copy {n})");
        if (NameIssue(state, owner, name) is { } issue)
            throw new InvalidOperationException(issue);
        var plan = new ListingPlan
        {
            // The copy keeps the source's owner: unassigned-character rows still mean that owner.
            Owner = source.Owner with { },
            Name = name,
            UpdatedAtUtc = nowUtc,
            Assignments = source.Assignments.Select(assignment => { var copy = Copy(assignment); copy.Id = Guid.NewGuid(); return copy; }).ToList(),
            Reserves = source.Reserves.Select(reserve => { var copy = Copy(reserve); copy.Id = Guid.NewGuid(); return copy; }).ToList(),
            ScopeCharacters = CopyScopeCharacters(source.ScopeCharacters),
            DefaultTerrace = PriceTerraceSpec.CopyOf(source.DefaultTerrace),
            ItemTerraces = CopyItemTerraces(source.ItemTerraces),
        };
        state.ListingPlans.Add(plan);
        state.Schema = "gooseworks-quartermaster-state/v5";
        return plan;
    }

    /// <summary>Deletes a plan and every Transfer Plan link to it. True when it existed.</summary>
    public static bool DeletePlan(QuartermasterState state, OwnerScope owner, Guid planId)
    {
        if (FindPlan(state, owner, planId) is not { } plan)
            return false;
        state.ListingPlans.Remove(plan);
        state.TransferPlanListingLinks.RemoveAll(link => link.ListingPlanId == planId);
        return true;
    }

    /// <summary>
    /// The current roster name of <paramref name="retainerId"/> for <paramref name="owner"/>, or null when the
    /// retainer is not assigned to that character in the latest roster observation. Retainer selection uses only
    /// this; a plan's saved <see cref="ListingPlanAssignment.RetainerName"/> is a display fallback.
    /// </summary>
    public static string? CurrentRetainerName(IReadOnlyDictionary<ulong, CachedRetainer> roster, OwnerScope owner, ulong retainerId) =>
        roster.GetValueOrDefault(retainerId) is { } retainer && retainer.Owner.Matches(owner) &&
        retainer.IsCurrentlyAssigned != false && !string.IsNullOrWhiteSpace(retainer.RetainerName)
            ? retainer.RetainerName
            : null;

    /// <summary>True when any plan's saved retainer name differs from the current roster name for the same ID.</summary>
    public static bool HasStaleRetainerNames(QuartermasterState state, IReadOnlyDictionary<ulong, CachedRetainer> roster) =>
        state.ListingPlans.Any(plan => plan.Owner.HasStableIdentity && plan.Assignments.Any(assignment =>
            CurrentRetainerName(roster, assignment.EffectiveOwner(plan.Owner), assignment.RetainerId) is { } current &&
            current != assignment.RetainerName));

    /// <summary>
    /// Rewrites stale retainer-name snapshots from the current roster, bumping each changed plan's revision.
    /// Retainers missing from the roster keep their saved name. Returns the number of assignments renamed.
    /// </summary>
    public static int RefreshRetainerNames(QuartermasterState state, IReadOnlyDictionary<ulong, CachedRetainer> roster, DateTime nowUtc)
    {
        var renamed = 0;
        foreach (var plan in state.ListingPlans.Where(plan => plan.Owner.HasStableIdentity))
        {
            var changed = 0;
            foreach (var assignment in plan.Assignments)
            {
                if (CurrentRetainerName(roster, assignment.EffectiveOwner(plan.Owner), assignment.RetainerId) is not { } current ||
                    current == assignment.RetainerName)
                    continue;
                assignment.RetainerName = current;
                changed++;
            }
            if (changed == 0)
                continue;
            plan.Revision = checked(plan.Revision + 1);
            plan.UpdatedAtUtc = nowUtc;
            renamed += changed;
        }
        return renamed;
    }

    /// <summary>
    /// A draft of the owner's plan <paramref name="planId"/>; with no id (or one that no longer exists), a new
    /// unsaved plan named <paramref name="newName"/> (default "Default").
    /// </summary>
    public static ListingPlanDraft Draft(
        QuartermasterState state,
        OwnerScope owner,
        Guid? planId,
        BrowserProjection projection,
        string? newName = null)
    {
        if (!owner.HasStableIdentity)
            throw new InvalidOperationException("Listing Plans require stable owner identity.");
        var existing = planId is { } id ? FindPlan(state, owner, id) : null;
        var incomplete = projection.Scopes
            .Where(scope => scope.Kind == BrowserScopeKind.Retainer &&
                            !projection.RetainerListingsCompleteByScope.GetValueOrDefault(scope.Key))
            .Select(scope => scope.RetainerId!.Value)
            .ToArray();
        if (existing is not null)
        {
            var assignments = existing.Assignments.Select(Copy).ToList();
            var reserves = existing.Reserves.Select(Copy).ToList();
            return new ListingPlanDraft
            {
                PlanId = existing.Id,
                SourceRevision = existing.Revision,
                Name = existing.Name,
                // The plan's owner, not the logged-in character: a participant editing a shared plan never takes it over.
                Owner = existing.Owner with { },
                Assignments = assignments,
                BaselineAssignments = assignments.Select(Copy).ToList(),
                Reserves = reserves,
                BaselineReserves = reserves.Select(Copy).ToList(),
                ScopeCharacters = CopyScopeCharacters(existing.ScopeCharacters),
                BaselineScopeCharacters = CopyScopeCharacters(existing.ScopeCharacters),
                DefaultTerrace = PriceTerraceSpec.CopyOf(existing.DefaultTerrace),
                BaselineDefaultTerrace = PriceTerraceSpec.CopyOf(existing.DefaultTerrace),
                ItemTerraces = CopyItemTerraces(existing.ItemTerraces),
                BaselineItemTerraces = CopyItemTerraces(existing.ItemTerraces),
                IncompleteListingRetainerIds = incomplete,
            };
        }

        return new ListingPlanDraft
        {
            PlanId = Guid.NewGuid(),
            IsNew = true,
            Name = string.IsNullOrWhiteSpace(newName) ? UniqueName(state, owner, ListingPlanDraft.DefaultPlanName) : newName.Trim(),
            Owner = owner with { },
            Assignments = [],
            BaselineAssignments = [],
            IncompleteListingRetainerIds = [],
        };
    }

    public static ListingPlan Apply(
        QuartermasterState state,
        OwnerScope owner,
        ListingPlanDraft draft,
        Func<uint, int> resolveMaxStack,
        IReadOnlySet<ulong> ownerRetainerIds,
        DateTime nowUtc) =>
        Apply(state, owner, draft, (assignments, reserves, _) => Validate(assignments, reserves, resolveMaxStack, ownerRetainerIds), nowUtc);

    /// <summary>
    /// <see cref="Apply(QuartermasterState, OwnerScope, ListingPlanDraft, Func{uint, int}, IReadOnlySet{ulong}, DateTime)"/>
    /// for a plan whose assignments may name retainers of any character on the service account
    /// (<see cref="Validate(IReadOnlyList{ListingPlanAssignment}, IReadOnlyList{ListingReserveRule}, Func{uint, int}, IReadOnlyDictionary{ulong, CachedRetainer}, OwnerScope)"/>).
    /// </summary>
    public static ListingPlan Apply(
        QuartermasterState state,
        OwnerScope owner,
        ListingPlanDraft draft,
        Func<uint, int> resolveMaxStack,
        IReadOnlyDictionary<ulong, CachedRetainer> roster,
        DateTime nowUtc) =>
        Apply(state, owner, draft, (assignments, reserves, planOwner) => Validate(assignments, reserves, resolveMaxStack, roster, planOwner), nowUtc);

    private static ListingPlan Apply(
        QuartermasterState state,
        OwnerScope owner,
        ListingPlanDraft draft,
        Func<IReadOnlyList<ListingPlanAssignment>, IReadOnlyList<ListingReserveRule>, OwnerScope, IReadOnlyList<ListingPlanValidationIssue>> validate,
        DateTime nowUtc)
    {
        if (!owner.HasStableIdentity || (draft.IsNew && !draft.Owner.Matches(owner)))
            throw new InvalidOperationException("Listing Plan owner identity does not match the current owner.");

        ListingPlan plan;
        IReadOnlyList<ListingPlanAssignment> candidate;
        IReadOnlyList<ListingReserveRule> candidateReserves;
        List<OwnerScope> candidateSources;
        PriceTerraceSpec? candidateDefault;
        List<ListingItemTerraceOverride> candidateTerraces;
        var didMerge = false;
        if (draft.IsNew)
        {
            if (state.ListingPlans.Any(existing => existing.Id == draft.PlanId))
                throw new InvalidOperationException("This Listing Plan was already saved.");
            if (NameIssue(state, owner, draft.Name) is { } nameIssue)
                throw new InvalidOperationException(nameIssue);
            plan = new ListingPlan { Id = draft.PlanId, Owner = owner with { }, Name = draft.Name.Trim() };
            candidate = draft.Assignments.Select(Copy).ToArray();
            candidateReserves = draft.Reserves.Select(Copy).ToArray();
            candidateSources = CopyScopeCharacters(draft.ScopeCharacters);
            candidateDefault = PriceTerraceSpec.CopyOf(draft.DefaultTerrace);
            candidateTerraces = CopyItemTerraces(draft.ItemTerraces);
        }
        else
        {
            plan = FindPlan(state, owner, draft.PlanId)
                   ?? throw new InvalidOperationException("This Listing Plan was deleted. Discard the draft to continue.");
            if (!draft.Owner.Matches(plan.Owner))
                throw new InvalidOperationException("Listing Plan owner identity does not match the current owner.");
            didMerge = plan.Revision != draft.SourceRevision;
            if (didMerge)
            {
                var conflicts = new List<ListingPlanValidationIssue>();
                candidate = MergeAssignments(draft.BaselineAssignments, draft.Assignments, plan.Assignments, conflicts);
                candidateReserves = MergeReserves(draft.BaselineReserves, draft.Reserves, plan.Reserves, conflicts);
                candidateSources = MergeScopeCharacters(draft.BaselineScopeCharacters, draft.ScopeCharacters, plan.ScopeCharacters, plan.Id, conflicts);
                candidateDefault = MergeValue(draft.BaselineDefaultTerrace, draft.DefaultTerrace, plan.DefaultTerrace, PriceTerraceSpec.Same,
                    PriceTerraceSpec.CopyOf, plan.Id, nameof(ListingPlan.DefaultTerrace), "Default terracing", conflicts);
                candidateTerraces = MergeValue(draft.BaselineItemTerraces, draft.ItemTerraces, plan.ItemTerraces, ListingItemTerraceOverride.Same,
                    t => CopyItemTerraces(t), plan.Id, nameof(ListingPlan.ItemTerraces), "Item terracing", conflicts)!;
                if (conflicts.Count != 0)
                    throw new ListingPlanConflictException(conflicts, candidate.Select(Copy).ToArray(),
                        plan.Assignments.Select(Copy).ToArray(), plan.Revision,
                        candidateReserves.Select(Copy).ToArray(), plan.Reserves.Select(Copy).ToArray());
            }
            else
            {
                candidate = draft.Assignments.Select(Copy).ToArray();
                candidateReserves = draft.Reserves.Select(Copy).ToArray();
                candidateSources = CopyScopeCharacters(draft.ScopeCharacters);
                candidateDefault = PriceTerraceSpec.CopyOf(draft.DefaultTerrace);
                candidateTerraces = CopyItemTerraces(draft.ItemTerraces);
            }
        }

        var issues = validate(candidate, candidateReserves, plan.Owner).Concat(ValidateScopeCharacters(candidateSources, plan.Owner, plan.Id)).ToArray();
        if (issues.Length != 0)
            throw new ListingPlanValidationException(issues,
                didMerge ? candidate.Select(Copy).ToArray() : null,
                didMerge ? plan.Assignments.Select(Copy).ToArray() : null,
                didMerge ? plan.Revision : 0,
                didMerge ? candidateReserves.Select(Copy).ToArray() : null,
                didMerge ? plan.Reserves.Select(Copy).ToArray() : null);
        plan.Assignments = candidate.Select(Copy).ToList();
        plan.Reserves = candidateReserves.Select(Copy).ToList();
        plan.ScopeCharacters = candidateSources;
        plan.DefaultTerrace = candidateDefault;
        plan.ItemTerraces = candidateTerraces;
        plan.UpdatedAtUtc = nowUtc;
        if (draft.IsNew)
            state.ListingPlans.Add(plan);
        else
            plan.Revision = checked(plan.Revision + 1);
        state.Schema = "gooseworks-quartermaster-state/v5";
        return plan;
    }

    public static IReadOnlyList<ListingPlanValidationIssue> Validate(
        IReadOnlyList<ListingPlanAssignment> assignments,
        Func<uint, int> resolveMaxStack,
        IReadOnlySet<ulong> ownerRetainerIds) =>
        Validate(assignments, resolveMaxStack, assignment => ownerRetainerIds.Contains(assignment.RetainerId),
            "Choose a retainer owned by this character.", planOwner: null);

    /// <summary>
    /// Validates assignments that may list on any character of the service account: each names a retainer the
    /// <paramref name="roster"/> currently assigns to the assignment's own character
    /// (<see cref="ListingPlanAssignment.EffectiveOwner"/>), and one retainer is never claimed for two characters.
    /// </summary>
    public static IReadOnlyList<ListingPlanValidationIssue> Validate(
        IReadOnlyList<ListingPlanAssignment> assignments,
        IReadOnlyList<ListingReserveRule> reserves,
        Func<uint, int> resolveMaxStack,
        IReadOnlyDictionary<ulong, CachedRetainer> roster,
        OwnerScope planOwner) =>
        Validate(assignments, resolveMaxStack,
                assignment => roster.GetValueOrDefault(assignment.RetainerId) is { } retainer && retainer.IsCurrentlyAssigned != false &&
                              SameCharacter(retainer.Owner, assignment.EffectiveOwner(planOwner)),
                "Choose a retainer owned by the character it lists on.", planOwner)
            .Concat(ValidateReserves(reserves, new HashSet<ulong>()))
            .ToArray();

    private static IReadOnlyList<ListingPlanValidationIssue> Validate(
        IReadOnlyList<ListingPlanAssignment> assignments,
        Func<uint, int> resolveMaxStack,
        Func<ListingPlanAssignment, bool> ownsRetainer,
        string retainerMessage,
        OwnerScope? planOwner)
    {
        var issues = new List<ListingPlanValidationIssue>();
        foreach (var duplicate in assignments.GroupBy(assignment => assignment.Id).Where(group => group.Count() > 1))
            issues.Add(new(duplicate.Key, "Id", "Listing assignment identities must be unique."));
        foreach (var assignment in assignments.Where(assignment => assignment.Enabled))
        {
            if (assignment.ItemId == 0)
                issues.Add(new(assignment.Id, nameof(assignment.ItemId), "Choose an item."));
            if (assignment.Quality == ItemQualityPolicy.Any)
                issues.Add(new(assignment.Id, nameof(assignment.Quality), "Listing quality must be explicitly NQ or HQ."));
            if (assignment.RetainerId == 0 || !ownsRetainer(assignment))
                issues.Add(new(assignment.Id, nameof(assignment.RetainerId), retainerMessage));
            if (assignment.ListingCount is < 1 or > MarketRunPlanner.ListingCapacity)
                issues.Add(new(assignment.Id, nameof(assignment.ListingCount), $"Listings must be between 1 and {MarketRunPlanner.ListingCapacity}."));
            var maxStack = assignment.ItemId == 0 ? 1 : Math.Max(1, resolveMaxStack(assignment.ItemId));
            if (assignment.QuantityPerListing < 1 || assignment.QuantityPerListing > maxStack)
                issues.Add(new(assignment.Id, nameof(assignment.QuantityPerListing), $"Quantity per listing must be between 1 and {maxStack:N0}."));
            if (assignment.UnitPrice is < 1 or > 999_999_999)
                issues.Add(new(assignment.Id, nameof(assignment.UnitPrice), "Unit price must be between 1 and 999,999,999 gil."));
        }
        foreach (var retainer in assignments.Where(assignment => assignment.Enabled).GroupBy(assignment => assignment.RetainerId))
        {
            var plannedSlots = retainer.Sum(assignment => assignment.ListingCount);
            if (plannedSlots <= MarketRunPlanner.ListingCapacity)
                continue;
            var retainerName = retainer.Select(assignment => assignment.RetainerName)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? $"Retainer {retainer.Key}";
            var message = $"{retainerName} has {plannedSlots:N0} / {MarketRunPlanner.ListingCapacity} planned listing slots.";
            foreach (var assignment in retainer)
                issues.Add(new(assignment.Id, "RetainerCapacity", message));
        }
        // A retainer belongs to exactly one character: the same id under two characters is a crossed edit.
        if (planOwner is not null)
            foreach (var retainer in assignments.Where(assignment => assignment.Enabled && assignment.RetainerId != 0).GroupBy(assignment => assignment.RetainerId))
            {
                var owners = retainer.Select(assignment => assignment.EffectiveOwner(planOwner)).ToArray();
                if (owners.Skip(1).All(other => SameCharacter(owners[0], other)))
                    continue;
                foreach (var assignment in retainer)
                    issues.Add(new(assignment.Id, nameof(assignment.Character), "This retainer is assigned under more than one character."));
            }
        return issues;
    }

    public static IReadOnlyList<ListingPlanValidationIssue> Validate(
        IReadOnlyList<ListingPlanAssignment> assignments,
        IReadOnlyList<ListingReserveRule> reserves,
        Func<uint, int> resolveMaxStack,
        IReadOnlySet<ulong> ownerRetainerIds) =>
        Validate(assignments, resolveMaxStack, ownerRetainerIds)
            .Concat(ValidateReserves(reserves, ownerRetainerIds))
            .ToArray();

    public static IReadOnlyList<ListingPlanValidationIssue> ValidateReserves(
        IReadOnlyList<ListingReserveRule> reserves,
        IReadOnlySet<ulong> ownerRetainerIds)
    {
        var issues = new List<ListingPlanValidationIssue>();
        foreach (var duplicate in reserves.GroupBy(reserve => reserve.Id).Where(group => group.Count() > 1))
            issues.Add(new(duplicate.Key, "Id", "Reserve rule identities must be unique."));
        var enabled = reserves.Where(reserve => reserve.Enabled).ToArray();
        foreach (var reserve in enabled)
        {
            if (reserve.ItemId == 0)
                issues.Add(new(reserve.Id, nameof(reserve.ItemId), "Choose an item."));
            if (reserve.Quality == ItemQualityPolicy.Any)
                issues.Add(new(reserve.Id, nameof(reserve.Quality), "Reserve quality must be explicitly NQ or HQ."));
            if (reserve.ReserveUnits is < 0 or > ListingReserveRule.MaxReserveUnits)
                issues.Add(new(reserve.Id, nameof(reserve.ReserveUnits), $"Reserve must be between 0 and {ListingReserveRule.MaxReserveUnits:N0} units."));
        }
        foreach (var duplicate in enabled.GroupBy(reserve => (reserve.ItemId, reserve.Quality)).Where(group => group.Count() > 1))
        {
            var name = duplicate.Select(reserve => reserve.ItemName).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ??
                       $"Item {duplicate.Key.ItemId}";
            foreach (var reserve in duplicate)
                issues.Add(new(reserve.Id, "ReserveDuplicate", $"{name} has more than one enabled reserve rule for this quality."));
        }
        return issues;
    }

    /// <summary>Why a home chain is invalid, or null: explicit retainers of identified characters, caps of 0 or more, each home once.</summary>
    public static string? HomesIssue(IReadOnlyList<PlacementHome>? homes)
    {
        if (homes is null)
            return "Reserve homes are missing.";
        if (homes.Any(home => home is null || home.RetainerId == 0))
            return "Every reserve home must name a retainer.";
        if (homes.Any(home => home.Character is not { HasStableIdentity: true }))
            return "Every reserve home must name a character by content id and home world.";
        if (homes.Any(home => home.MaxUnits is < 0))
            return "A reserve home cap cannot be negative.";
        for (var index = 1; index < homes.Count; index++)
            if (homes.Take(index).Any(earlier => earlier.SameHome(homes[index].Character, homes[index].RetainerId)))
                return "A reserve home is listed more than once.";
        return null;
    }

    public static TransferPlanListingLink Link(
        QuartermasterState state,
        OwnerScope owner,
        Guid stowagePlanId,
        Guid listingPlanId,
        uint itemId,
        ItemQualityPolicy quality)
    {
        if (quality == ItemQualityPolicy.Any)
            throw new InvalidOperationException("Listing demand links require exact NQ or HQ quality.");
        _ = state.StowagePlans.Single(plan => !plan.IsEphemeral && plan.Id == stowagePlanId && plan.Owner.Matches(owner));
        var listingPlan = state.ListingPlans.Single(plan => plan.Id == listingPlanId && plan.Owner.Matches(owner));
        if (!listingPlan.Assignments.Any(assignment => assignment.Enabled && assignment.ItemId == itemId && assignment.Quality == quality))
            throw new InvalidOperationException("The Listing Plan has no enabled assignment for this item and quality.");
        if (!state.PlanItems.Any(rule => rule.StowagePlanId == stowagePlanId && rule.ItemId == itemId &&
                                         rule.Quality == quality && rule.Enabled))
            throw new InvalidOperationException("The Transfer Plan needs an enabled exact-quality base target before listing demand can be linked.");
        var existing = state.TransferPlanListingLinks.SingleOrDefault(link =>
            link.StowagePlanId == stowagePlanId && link.ListingPlanId == listingPlanId &&
            link.ItemId == itemId && link.Quality == quality);
        if (existing is not null)
            return existing;
        var link = new TransferPlanListingLink
        {
            StowagePlanId = stowagePlanId,
            ListingPlanId = listingPlanId,
            ItemId = itemId,
            Quality = quality,
        };
        state.TransferPlanListingLinks.Add(link);
        return link;
    }

    public static bool Unlink(
        QuartermasterState state,
        OwnerScope owner,
        Guid stowagePlanId,
        Guid listingPlanId,
        uint itemId,
        ItemQualityPolicy quality)
    {
        _ = state.StowagePlans.Single(plan => !plan.IsEphemeral && plan.Id == stowagePlanId && plan.Owner.Matches(owner));
        _ = state.ListingPlans.Single(plan => plan.Id == listingPlanId && plan.Owner.Matches(owner));
        return state.TransferPlanListingLinks.RemoveAll(link =>
            link.StowagePlanId == stowagePlanId && link.ListingPlanId == listingPlanId &&
            link.ItemId == itemId && link.Quality == quality) > 0;
    }

    public static ListingPlanAssignment AssignmentFromListings(IReadOnlyList<ListingRow> listings)
    {
        if (listings.Count == 0) throw new ArgumentException("At least one listing is required.", nameof(listings));
        var first = listings[0];
        if (listings.Any(row => row.RetainerId != first.RetainerId || row.ItemId != first.ItemId ||
            row.Quality != first.Quality || row.Quantity != first.Quantity ||
            row.UnitPrice.IsKnown != first.UnitPrice.IsKnown ||
            (row.UnitPrice.IsKnown && row.UnitPrice.Value != first.UnitPrice.Value)))
            throw new ArgumentException("Listings must share item, quality, retainer, shape and price evidence.", nameof(listings));
        return new ListingPlanAssignment
        {
            ItemId = first.ItemId, ItemName = first.ItemName,
            Quality = first.Quality == FfxivItemQuality.HQ ? ItemQualityPolicy.HqOnly : ItemQualityPolicy.NqOnly,
            RetainerId = first.RetainerId, RetainerName = first.RetainerName,
            ListingCount = listings.Count, QuantityPerListing = first.Quantity,
            UnitPrice = first.UnitPrice.IsKnown ? checked((int)first.UnitPrice.Value) : 0,
        };
    }

    public static ListingPlanAssignment Copy(ListingPlanAssignment source) => new()
    {
        Id = source.Id,
        ItemId = source.ItemId,
        ItemName = source.ItemName,
        Quality = source.Quality,
        RetainerId = source.RetainerId,
        RetainerName = source.RetainerName,
        Character = source.Character is { } character ? character with { } : null,
        ListingCount = source.ListingCount,
        QuantityPerListing = source.QuantityPerListing,
        UnitPrice = source.UnitPrice,
        Enabled = source.Enabled,
    };

    public static ListingReserveRule Copy(ListingReserveRule source) => new()
    {
        Id = source.Id,
        ItemId = source.ItemId,
        ItemName = source.ItemName,
        Quality = source.Quality,
        ReserveUnits = source.ReserveUnits,
        Enabled = source.Enabled,
    };

    public static bool ReserveEquals(ListingReserveRule left, ListingReserveRule right) =>
        left.Id == right.Id && left.ItemId == right.ItemId && left.ItemName == right.ItemName &&
        left.Quality == right.Quality && left.ReserveUnits == right.ReserveUnits && left.Enabled == right.Enabled;

    private static IReadOnlyList<ListingPlanAssignment> MergeAssignments(
        IReadOnlyList<ListingPlanAssignment> baseline,
        IReadOnlyList<ListingPlanAssignment> draft,
        IReadOnlyList<ListingPlanAssignment> current,
        List<ListingPlanValidationIssue> conflicts) =>
        MergeById(baseline, draft, current, assignment => assignment.Id, Copy, AssignmentEquals, MergeFields,
            "Assignment", "assignment", conflicts);

    private static IReadOnlyList<ListingReserveRule> MergeReserves(
        IReadOnlyList<ListingReserveRule> baseline,
        IReadOnlyList<ListingReserveRule> draft,
        IReadOnlyList<ListingReserveRule> current,
        List<ListingPlanValidationIssue> conflicts) =>
        MergeById(baseline, draft, current, reserve => reserve.Id, Copy, ReserveEquals, MergeFields,
            "Reserve", "reserve rule", conflicts);

    private static IReadOnlyList<T> MergeById<T>(
        IReadOnlyList<T> baseline,
        IReadOnlyList<T> draft,
        IReadOnlyList<T> current,
        Func<T, Guid> identity,
        Func<T, T> copy,
        Func<T, T, bool> equals,
        Func<T, T, T, Guid, List<ListingPlanValidationIssue>, T> mergeFields,
        string field,
        string noun,
        List<ListingPlanValidationIssue> conflicts) where T : class
    {
        var baselineById = baseline.ToDictionary(identity);
        var draftById = draft.ToDictionary(identity);
        var currentById = current.ToDictionary(identity);
        var order = draft.Select(identity)
            .Concat(current.Select(identity))
            .Distinct()
            .ToArray();
        var merged = new List<T>();
        foreach (var id in order)
        {
            baselineById.TryGetValue(id, out var original);
            draftById.TryGetValue(id, out var edited);
            currentById.TryGetValue(id, out var canonical);
            if (original is null)
            {
                if (edited is not null && canonical is not null && !equals(edited, canonical))
                {
                    conflicts.Add(new(id, field, $"This newly added {noun} has two different versions."));
                    merged.Add(copy(edited));
                }
                else if (edited is not null || canonical is not null)
                    merged.Add(copy(edited ?? canonical!));
                continue;
            }
            if (edited is null || canonical is null)
            {
                var survivor = edited ?? canonical;
                if (survivor is not null && !equals(survivor, original))
                {
                    conflicts.Add(new(id, field, $"This {noun} was deleted in one revision and edited in another."));
                    if (edited is not null)
                        merged.Add(copy(edited));
                }
                continue;
            }

            merged.Add(mergeFields(original, edited, canonical, id, conflicts));
        }
        return merged;
    }

    private static ListingReserveRule MergeFields(
        ListingReserveRule original,
        ListingReserveRule edited,
        ListingReserveRule canonical,
        Guid id,
        List<ListingPlanValidationIssue> conflicts)
    {
        var result = Copy(original);
        result.ItemId = Merge(original.ItemId, edited.ItemId, canonical.ItemId, id, nameof(result.ItemId), conflicts);
        result.ItemName = Merge(original.ItemName, edited.ItemName, canonical.ItemName, id, nameof(result.ItemName), conflicts);
        result.Quality = Merge(original.Quality, edited.Quality, canonical.Quality, id, nameof(result.Quality), conflicts);
        result.ReserveUnits = Merge(original.ReserveUnits, edited.ReserveUnits, canonical.ReserveUnits, id, nameof(result.ReserveUnits), conflicts);
        result.Enabled = Merge(original.Enabled, edited.Enabled, canonical.Enabled, id, nameof(result.Enabled), conflicts);
        return result;
    }

    private static ListingPlanAssignment MergeFields(
        ListingPlanAssignment original,
        ListingPlanAssignment edited,
        ListingPlanAssignment canonical,
        Guid id,
        List<ListingPlanValidationIssue> conflicts)
    {
        var result = Copy(original);
        result.ItemId = Merge(original.ItemId, edited.ItemId, canonical.ItemId, id, nameof(result.ItemId), conflicts);
        result.ItemName = Merge(original.ItemName, edited.ItemName, canonical.ItemName, id, nameof(result.ItemName), conflicts);
        result.Quality = Merge(original.Quality, edited.Quality, canonical.Quality, id, nameof(result.Quality), conflicts);
        result.RetainerId = Merge(original.RetainerId, edited.RetainerId, canonical.RetainerId, id, nameof(result.RetainerId), conflicts);
        result.Character = Merge(original.Character, edited.Character, canonical.Character, id, nameof(result.Character), conflicts);
        // The name is a display snapshot of the retainer ID, never an edit of its own: it follows whichever ID won,
        // preferring the canonical (roster-refreshed) name for the same ID so a rename never conflicts a draft.
        result.RetainerName = result.RetainerId == canonical.RetainerId && !string.IsNullOrWhiteSpace(canonical.RetainerName)
            ? canonical.RetainerName
            : result.RetainerId == edited.RetainerId ? edited.RetainerName : original.RetainerName;
        result.ListingCount = Merge(original.ListingCount, edited.ListingCount, canonical.ListingCount, id, nameof(result.ListingCount), conflicts);
        result.QuantityPerListing = Merge(original.QuantityPerListing, edited.QuantityPerListing, canonical.QuantityPerListing, id, nameof(result.QuantityPerListing), conflicts);
        result.UnitPrice = Merge(original.UnitPrice, edited.UnitPrice, canonical.UnitPrice, id, nameof(result.UnitPrice), conflicts);
        result.Enabled = Merge(original.Enabled, edited.Enabled, canonical.Enabled, id, nameof(result.Enabled), conflicts);
        return result;
    }

    private static T Merge<T>(
        T baseline,
        T draft,
        T current,
        Guid assignmentId,
        string field,
        ICollection<ListingPlanValidationIssue> conflicts,
        IEqualityComparer<T>? equality = null)
    {
        var comparer = equality ?? EqualityComparer<T>.Default;
        if (comparer.Equals(draft, baseline))
            return current;
        if (comparer.Equals(current, baseline) || comparer.Equals(draft, current))
            return draft;
        conflicts.Add(new(assignmentId, field, $"{field} changed in both revisions (current: {current})."));
        return draft;
    }

    public static bool AssignmentEquals(ListingPlanAssignment left, ListingPlanAssignment right) =>
        left.Id == right.Id && left.ItemId == right.ItemId && left.ItemName == right.ItemName &&
        left.Quality == right.Quality && left.RetainerId == right.RetainerId &&
        left.RetainerName == right.RetainerName && Equals(left.Character, right.Character) &&
        left.ListingCount == right.ListingCount &&
        left.QuantityPerListing == right.QuantityPerListing && left.UnitPrice == right.UnitPrice &&
        left.Enabled == right.Enabled;

    /// <summary>
    /// One character for listing: by content id when both carry one (a world transfer keeps it), else by name and world.
    /// </summary>
    public static bool SameCharacter(OwnerScope left, OwnerScope right) => PlacementHome.SameCharacter(left, right);

    /// <summary>
    /// The characters a plan lists on, each once: the plan owner first when any enabled assignment lists on it, then the
    /// others in the order their first enabled assignment appears. A plan with no enabled assignment lists on its owner.
    /// </summary>
    public static IReadOnlyList<OwnerScope> ParticipatingCharacters(ListingPlan plan)
    {
        var characters = new List<OwnerScope>();
        foreach (var assignment in plan.Assignments.Where(assignment => assignment.Enabled))
        {
            var character = assignment.EffectiveOwner(plan.Owner);
            if (!characters.Any(known => SameCharacter(known, character)))
                characters.Add(character);
        }
        var ownerIndex = characters.FindIndex(character => SameCharacter(character, plan.Owner));
        if (ownerIndex > 0)
        {
            var owner = characters[ownerIndex];
            characters.RemoveAt(ownerIndex);
            characters.Insert(0, owner);
        }
        return characters.Count == 0 ? [plan.Owner] : characters;
    }

    /// <summary>The plan owner, every character an assignment lists on, and every other scope character.</summary>
    private static IEnumerable<OwnerScope> ListingPlanCharacters(ListingPlan plan) =>
        plan.Assignments.Select(assignment => assignment.EffectiveOwner(plan.Owner)).Append(plan.Owner).Concat(plan.ScopeCharacters);

    /// <summary>
    /// The plan's scope, each character once: the owner first, then the characters its enabled assignments list on in
    /// plan order (<see cref="ParticipatingCharacters"/>), then characters whose assignments are all disabled (the
    /// Market tab shows them in scope, locked by their slots), then the other characters added to it
    /// (<see cref="ListingPlan.ScopeCharacters"/>) in their order. Every scope character's stock counts toward the plan;
    /// only <see cref="ParticipatingCharacters"/> run.
    /// </summary>
    public static IReadOnlyList<OwnerScope> Scope(ListingPlan plan)
    {
        var scope = new List<OwnerScope> { plan.Owner };
        foreach (var character in ParticipatingCharacters(plan)
                     .Concat(plan.Assignments.Select(assignment => assignment.EffectiveOwner(plan.Owner)))
                     .Concat(plan.ScopeCharacters.Where(c => c is { HasStableIdentity: true })))
            if (!scope.Any(known => SameCharacter(known, character)))
                scope.Add(character);
        return scope;
    }

    /// <summary>True when any enabled assignment lists on a character other than the plan owner.</summary>
    public static bool IsMultiCharacter(ListingPlan plan) =>
        plan.Assignments.Any(assignment => assignment.Enabled && !SameCharacter(assignment.EffectiveOwner(plan.Owner), plan.Owner));

    /// <summary>
    /// The slice of <paramref name="plan"/> that lists on <paramref name="character"/>, as a plan owned by that character
    /// with the same id and revision: its assignments (enabled or not) and, on the plan owner only, the reserves. Every
    /// single-character planner and executor runs unchanged on this slice; nothing outside the plan is ever added.
    /// </summary>
    public static ListingPlan ForCharacter(ListingPlan plan, OwnerScope character)
    {
        var isOwner = SameCharacter(character, plan.Owner);
        return new ListingPlan
        {
            Id = plan.Id,
            Revision = plan.Revision,
            Owner = isOwner ? plan.Owner with { } : character with { },
            Name = plan.Name,
            UpdatedAtUtc = plan.UpdatedAtUtc,
            Assignments = plan.Assignments.Where(assignment => SameCharacter(assignment.EffectiveOwner(plan.Owner), character))
                .Select(Copy).ToList(),
            Reserves = isOwner ? plan.Reserves.Select(Copy).ToList() : [],
        };
    }

    /// <summary>The character whose retainer <paramref name="retainerId"/> is in <paramref name="plan"/>; null when no assignment names it.</summary>
    public static OwnerScope? RetainerOwner(ListingPlan plan, ulong retainerId) =>
        plan.Assignments.FirstOrDefault(assignment => assignment.RetainerId == retainerId)?.EffectiveOwner(plan.Owner);

    /// <summary>
    /// The slice of <paramref name="plan"/> that lists on one retainer, with the same id, revision, name and
    /// scope: its owner is the retainer's character exactly as <see cref="ForCharacter"/> names it (so a market run's
    /// plan checks pass on that character), its assignments are that retainer's (enabled or not), and its reserves are
    /// the plan owner's reserves of the items that retainer lists (none on another character's retainer). A market run
    /// over the slice restocks and reprices that retainer alone; the plan itself is never changed.
    /// </summary>
    public static ListingPlan ForRetainer(ListingPlan plan, ulong retainerId)
    {
        var character = RetainerOwner(plan, retainerId) ?? plan.Owner;
        var isOwner = SameCharacter(character, plan.Owner);
        var assignments = plan.Assignments.Where(assignment => assignment.RetainerId == retainerId).Select(Copy).ToList();
        var items = assignments.Select(assignment => (assignment.ItemId, assignment.Quality)).ToHashSet();
        return new ListingPlan
        {
            Id = plan.Id,
            Revision = plan.Revision,
            Owner = isOwner ? plan.Owner with { } : character with { },
            Name = plan.Name,
            UpdatedAtUtc = plan.UpdatedAtUtc,
            Assignments = assignments,
            Reserves = isOwner ? plan.Reserves.Where(reserve => items.Contains((reserve.ItemId, reserve.Quality))).Select(Copy).ToList() : [],
            ScopeCharacters = CopyScopeCharacters(plan.ScopeCharacters),
        };
    }

    /// <summary>
    /// The part of <paramref name="slice"/> that concerns <paramref name="items"/>, with the same id, revision, owner,
    /// name and scope: those items' assignments (enabled or not) and reserves. A market run over it lists and
    /// reprices those items alone; <paramref name="slice"/> itself is never changed.
    /// </summary>
    public static ListingPlan ForItems(ListingPlan slice, IReadOnlySet<uint> items) => new()
    {
        Id = slice.Id,
        Revision = slice.Revision,
        Owner = slice.Owner with { },
        Name = slice.Name,
        UpdatedAtUtc = slice.UpdatedAtUtc,
        Assignments = slice.Assignments.Where(assignment => items.Contains(assignment.ItemId)).Select(Copy).ToList(),
        Reserves = slice.Reserves.Where(reserve => items.Contains(reserve.ItemId)).Select(Copy).ToList(),
        ScopeCharacters = CopyScopeCharacters(slice.ScopeCharacters),
    };

    /// <summary>
    /// Sets one item's unit price on every assignment of it at that quality, whichever character lists it, so two
    /// characters of one plan never drift apart on the same board. A row can still be given its own price afterwards.
    /// Returns the number of assignments whose price changed.
    /// </summary>
    public static int SetItemPrice(IEnumerable<ListingPlanAssignment> assignments, uint itemId, ItemQualityPolicy quality, int unitPrice)
    {
        var changed = 0;
        foreach (var assignment in assignments.Where(assignment => assignment.ItemId == itemId && assignment.Quality == quality))
        {
            if (assignment.UnitPrice == unitPrice)
                continue;
            assignment.UnitPrice = unitPrice;
            changed++;
        }
        return changed;
    }

    /// <inheritdoc cref="SetItemPrice(IEnumerable{ListingPlanAssignment}, uint, ItemQualityPolicy, int)"/>
    public static int SetItemPrice(ListingPlanDraft draft, uint itemId, ItemQualityPolicy quality, int unitPrice) =>
        SetItemPrice(draft.Assignments, itemId, quality, unitPrice);

    /// <summary>Why the plan's scope is unusable: each added character must be identified, and added once.</summary>
    public static IReadOnlyList<ListingPlanValidationIssue> ValidateScopeCharacters(IReadOnlyList<OwnerScope> sources, OwnerScope planOwner, Guid planId)
    {
        var issues = new List<ListingPlanValidationIssue>();
        if (sources.Any(source => source is not { HasStableIdentity: true }))
            issues.Add(new(planId, nameof(ListingPlan.ScopeCharacters), "Every character in the plan must be named by content id and home world."));
        for (var index = 1; index < sources.Count; index++)
            if (sources.Take(index).Any(earlier => SameCharacter(earlier, sources[index])))
            {
                issues.Add(new(planId, nameof(ListingPlan.ScopeCharacters), $"{sources[index].CharacterName} is in the plan more than once."));
                break;
            }
        return issues;
    }

    public static List<ListingItemTerraceOverride> CopyItemTerraces(IEnumerable<ListingItemTerraceOverride>? terraces) =>
        (terraces ?? []).Select(terrace => terrace.Copy()).ToList();

    /// <summary>A plan-level value merges whole: the side that changed it wins, both changing it differently conflicts.</summary>
    private static T? MergeValue<T>(T? baseline, T? draft, T? current, Func<T, T, bool> same, Func<T?, T?> copy,
        Guid planId, string field, string label, List<ListingPlanValidationIssue> conflicts) where T : class
    {
        bool Same(T? left, T? right) => left is null || right is null ? left is null && right is null : same(left, right);
        if (Same(draft, baseline))
            return copy(current);
        if (!Same(current, baseline) && !Same(draft, current))
            conflicts.Add(new(planId, field, $"{label} changed in both revisions."));
        return copy(draft);
    }

    /// <summary>The item's terracing override, or null when it inherits the plan default.</summary>
    public static ListingItemTerraceOverride? FindTerrace(IEnumerable<ListingItemTerraceOverride> terraces, uint itemId, ItemQualityPolicy quality) =>
        terraces.FirstOrDefault(t => t.ItemId == itemId && t.Quality == quality);

    /// <summary>The spec an item terraces by: its custom override, else Flat when forced, else the plan default (null is Flat).</summary>
    public static PriceTerraceSpec? EffectiveTerrace(PriceTerraceSpec? planDefault, IEnumerable<ListingItemTerraceOverride> terraces,
        uint itemId, ItemQualityPolicy quality) =>
        FindTerrace(terraces, itemId, quality) switch
        {
            { ForceFlat: true } => null,
            { Spec: { } spec } => spec,
            _ => planDefault,
        };

    /// <summary>
    /// The item's Surface per character, as the terrace planner lays it out: the plan owner first, then the other
    /// characters by first assignment; each character's retainers in first-assignment order with their enabled planned slots.
    /// </summary>
    public static IReadOnlyList<(OwnerScope Character, TerraceCharacterSurface Surface)> TerraceSurfaces(
        IReadOnlyList<ListingPlanAssignment> assignments, OwnerScope planOwner, uint itemId, ItemQualityPolicy quality)
    {
        var characters = new List<(OwnerScope Character, List<(ulong RetainerId, int Slots)> Retainers)>();
        var rows = assignments.Where(a => a.ItemId == itemId && a.Quality == quality && a.Enabled && a.ListingCount > 0)
            .OrderBy(a => SameCharacter(a.EffectiveOwner(planOwner), planOwner) ? 0 : 1);
        foreach (var a in rows)
        {
            var character = a.EffectiveOwner(planOwner);
            var index = characters.FindIndex(c => SameCharacter(c.Character, character));
            if (index < 0) { characters.Add((character, [])); index = characters.Count - 1; }
            var retainers = characters[index].Retainers;
            var at = retainers.FindIndex(r => r.RetainerId == a.RetainerId);
            if (at < 0) retainers.Add((a.RetainerId, a.ListingCount));
            else retainers[at] = (a.RetainerId, retainers[at].Slots + a.ListingCount);
        }
        return characters.Select(c => (c.Character, new TerraceCharacterSurface(
            c.Retainers.Select(r => new TerraceRetainerSurface(r.RetainerId, r.Slots)).ToArray()))).ToArray();
    }

    /// <summary>The item's Floor in a plan: its lowest positive planned price among enabled slots, or 0 when unpriced.</summary>
    public static int ItemFloor(IEnumerable<ListingPlanAssignment> assignments, uint itemId, ItemQualityPolicy quality) =>
        assignments.Where(a => a.ItemId == itemId && a.Quality == quality && a.Enabled && a.ListingCount > 0 && a.UnitPrice > 0)
            .Select(a => a.UnitPrice).DefaultIfEmpty(0).Min();

    private static List<OwnerScope> CopyScopeCharacters(IEnumerable<OwnerScope>? sources) =>
        (sources ?? []).Select(source => source with { }).ToList();

    private static bool SameScopeCharacters(IReadOnlyList<OwnerScope> left, IReadOnlyList<OwnerScope> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => pair.First == pair.Second);

    /// <summary>The scope merges as one value: the side that changed it wins, both changing it differently conflicts.</summary>
    private static List<OwnerScope> MergeScopeCharacters(
        IReadOnlyList<OwnerScope> baseline,
        IReadOnlyList<OwnerScope> draft,
        IReadOnlyList<OwnerScope> current,
        Guid planId,
        List<ListingPlanValidationIssue> conflicts)
    {
        if (SameScopeCharacters(draft, baseline))
            return CopyScopeCharacters(current);
        if (!SameScopeCharacters(current, baseline) && !SameScopeCharacters(draft, current))
            conflicts.Add(new(planId, nameof(ListingPlan.ScopeCharacters), "The plan's characters changed in both revisions."));
        return CopyScopeCharacters(draft);
    }
}
