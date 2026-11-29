namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.Linq;

public sealed class PropertiesReadPage
{
    public PropertiesReadPage(string elementHandle, IReadOnlyList<PropertyReadItem> items, bool partial)
    {
        this.ElementHandle = elementHandle;
        this.Items = Array.AsReadOnly(items.ToArray());
        this.Partial = partial;
    }

    public string ElementHandle { get; }

    public IReadOnlyList<PropertyReadItem> Items { get; }

    public bool Partial { get; }
}
