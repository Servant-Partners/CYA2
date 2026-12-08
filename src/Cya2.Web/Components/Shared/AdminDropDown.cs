using Radzen.Blazor;

namespace cya2.Components.Shared;

public class AdminDropDown<TValue> : RadzenDropDown<TValue>
{
    protected override void OnInitialized()
    {
        base.OnInitialized();
        // Keep native focus IDs aligned with the Admin-only popup CSS/JS scope.
        UniqueID = $"custom-dropdown-{UniqueID}";
    }

    protected override async Task OnSelectItem(object? item, bool isFromKey = false)
    {
        if (Disabled || ReadOnly)
        {
            return;
        }

        // Reselecting an Add New entry must still reset the Admin editor.
        var reselected = item is not null && Equals(item, SelectedItem) && (!isFromKey || isPopupOpen);
        await base.OnSelectItem(item, isFromKey);
        if (reselected)
        {
            await ValueChanged.InvokeAsync(Value);
        }
    }
}