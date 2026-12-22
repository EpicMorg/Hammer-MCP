using System.ComponentModel;

namespace HammerMcp.App.Views;

/// <summary>One "key: value" line of the Meta info list; changes in place so a refresh keeps the selection.</summary>
public sealed class MetaRow : INotifyPropertyChanged
{
    private string _key = "", _value = "";

    public string Key { get => _key; set => Set(ref _key, value, nameof(Key)); }
    public string Value { get => _value; set => Set(ref _value, value, nameof(Value)); }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string field, string value, string name)
    {
        if (field == value)
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
