using RQ.Domain;
using RQ.Planning;
using Franthropy.Dalamud.UI.Filtering;

namespace RQ.UI;

public enum WorkbenchView { Stock, Restock, Stowage, ItemGroups, Listings, Activity, Plans }

internal sealed record RemovedLines(Guid PlanId, string Label, IReadOnlyList<TargetPlanItem> Rules, IReadOnlyList<TransferPlanListingLink> Links);

public sealed class WorkbenchState
{
    private readonly HashSet<uint> expanded = [];
    public WorkbenchView View { get; set; }
    public Guid? SelectedRestockPlanId { get; set; }
    internal RemovedLines? LastRemoved { get; set; }
    public Guid? SelectedStowagePlanId
    {
        get;
        set
        {
            if (field != value)
                LastRemoved = null;
            field = value;
        }
    }
    /// <summary>Courier plans open as the allocation matrix; false shows the compact list. Kept across plan switches.</summary>
    public bool CourierMatrixView { get; set; } = true;
    public string ScopeKey { get; set; } = BrowserScope.AllKey;
    public DalamudFilterAutocompleteState ItemFilterState { get; } = new();
    public DalamudFilterAutocompleteState ListingFilterState { get; } = new();
    public ulong? SelectedListingRetainerId { get; set; }
    /// <summary>The Market tab's active Listing Plan; null means the owner's default plan. Cleared when the owner changes.</summary>
    public Guid? SelectedListingPlanId { get; set; }
    private OwnerScope? listingOwner;
    private readonly HashSet<ulong> expandedListingRetainers = [];
    public bool IsListingExpanded(ulong id) => expandedListingRetainers.Contains(id);
    public void ExpandListing(ulong id) => expandedListingRetainers.Add(id);
    public void ToggleListing(ulong id)
    {
        if (!expandedListingRetainers.Add(id)) expandedListingRetainers.Remove(id);
        SelectedListingRetainerId = id;
    }
    public void EnsureListingOwner(OwnerScope owner)
    {
        if (listingOwner == owner) return;
        listingOwner = owner;
        expandedListingRetainers.Clear();
        SelectedListingRetainerId = null;
        // The selected plan stays: a shared plan remains open on each of its characters, and SelectedOrDefault falls back
        // to the new character's default when it does not take part.
        HighlightedListingItem = null;
        ScrollToListingRetainer = false;
        ScrollToListingDetail = null;
        ListingFilterState.SetExpression(string.Empty);
    }
    public ListingItemKey? HighlightedListingItem { get; set; }
    public bool ScrollToListingRetainer { get; set; }
    public ListingItemKey? ScrollToListingDetail { get; set; }
    public ItemQualityPolicy SelectedStockListingQuality { get; set; } = ItemQualityPolicy.NqOnly;
    public uint? FocusedStockItemId { get; set; }
    public StockGroup? SelectedStock { get; private set; }
    public string StagedTargetText { get; set; } = string.Empty;

    public int? StagedTarget => int.TryParse(StagedTargetText.Trim(), out var value) ? value : null;
    public bool CanApply => SelectedStock is not null && StagedTarget is > 0;

    public void Select(StockGroup stock)
    {
        SelectedStock = stock;
        StagedTargetText = string.Empty;
    }

    public void ClearSelection()
    {
        SelectedStock = null;
        StagedTargetText = string.Empty;
    }

    public bool Apply(IList<TargetPlanItem> plan)
    {
        if (!CanApply || SelectedStock is null || StagedTarget is not { } target)
            return false;
        var applied = WithdrawalPlanStager.TryUpsert(plan, SelectedStock, target);
        if (applied)
            ClearSelection();
        return applied;
    }

    public bool IsExpanded(uint itemId) => expanded.Contains(itemId);
    public void ToggleExpanded(uint itemId)
    {
        if (!expanded.Add(itemId))
            expanded.Remove(itemId);
    }

    public void EnsureScope(BrowserProjection projection)
    {
        if (projection.Scopes.All(scope => scope.Key != ScopeKey))
        {
            ScopeKey = BrowserScope.AllKey;
            ClearSelection();
        }
    }

    public void RequestView(WorkbenchView view) => View = view;
}
