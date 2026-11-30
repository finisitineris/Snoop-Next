namespace Snoop.Bridge.Contracts;

using System;
using System.Collections.Generic;
using System.Linq;

public sealed class ElementSummary
{
    public ElementSummary(string elementHandle, string type, string? name, IEnumerable<ElementPathSegment> path,
        bool pathPartial, ElementBounds? bounds, IEnumerable<string> capabilities)
    {
        this.ElementHandle = elementHandle;
        this.Type = type;
        this.Name = name;
        this.Path = Array.AsReadOnly(path.ToArray());
        this.PathPartial = pathPartial;
        this.Bounds = bounds;
        this.Capabilities = Array.AsReadOnly(capabilities.ToArray());
    }

    public string ElementHandle { get; }

    public string Type { get; }

    public string? Name { get; }

    public IReadOnlyList<ElementPathSegment> Path { get; }

    public bool PathPartial { get; }

    public ElementBounds? Bounds { get; }

    public IReadOnlyList<string> Capabilities { get; }
}

public sealed class ElementPathSegment
{
    public ElementPathSegment(string type, string? name)
    {
        this.Type = type;
        this.Name = name;
    }

    public string Type { get; }

    public string? Name { get; }
}

public sealed class ElementBounds
{
    public ElementBounds(double x, double y, double width, double height)
    {
        this.X = x;
        this.Y = y;
        this.Width = width;
        this.Height = height;
    }

    public double X { get; }

    public double Y { get; }

    public double Width { get; }

    public double Height { get; }
}
