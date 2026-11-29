namespace Snoop.Bridge.Contracts;

public sealed class PropertyReadItem
{
    public PropertyReadItem(string name, object? value, string valueSource, bool isWritable, bool isDataBound)
    {
        this.Name = name;
        this.Value = value;
        this.ValueSource = valueSource;
        this.IsWritable = isWritable;
        this.IsDataBound = isDataBound;
    }

    public string Name { get; }

    public object? Value { get; }

    public string ValueSource { get; }

    public bool IsWritable { get; }

    public bool IsDataBound { get; }
}
