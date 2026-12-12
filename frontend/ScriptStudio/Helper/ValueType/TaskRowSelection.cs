using MFAAvalonia.Configuration;
using MFAAvalonia.ViewModels.Pages;

namespace MFAAvalonia.Helper.ValueType;

public partial class DragItemViewModel
{
    // The queue can update all controls before committing one snapshot.
    internal bool UpdateCheck(bool? value)
    {
        if (IsResourceOptionItem || !SetProperty(ref _isCheckedWithNull, value, nameof(IsCheckedWithNull))) return false;
        if (InterfaceItem != null) InterfaceItem.Check = value;
        OnPropertyChanged(nameof(IsChecked));
        return true;
    }

    private void SetChecked(bool? value)
    {
        if (!_isInitialized)
        {
            _isInitialized = true;
            SetProperty(ref _isCheckedWithNull, value, nameof(IsCheckedWithNull));
            return;
        }
        if (!UpdateCheck(value) || ConfigurationManager.IsSwitching) return;
        // New clones and preset rows are not yet members. Never save them into a different active tab.
        if (OwnerViewModel is { } owner && owner.TaskItemViewModels.Contains(this)) owner.SaveQueueChanges();
    }
}
