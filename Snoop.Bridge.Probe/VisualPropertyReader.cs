namespace Snoop.Bridge.Probe;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Data;

using Snoop.Bridge.Contracts;

internal static class VisualPropertyReader
{
    // Keep the built-in property registrations in ordinal name order.
    private static readonly DependencyProperty[] ReadableProperties =
    {
        FrameworkElement.ActualHeightProperty,
        FrameworkElement.ActualWidthProperty,
        UIElement.ClipToBoundsProperty,
        FrameworkElement.FlowDirectionProperty,
        FrameworkElement.HeightProperty,
        FrameworkElement.HorizontalAlignmentProperty,
        UIElement.IsEnabledProperty,
        UIElement.IsHitTestVisibleProperty,
        UIElement.IsVisibleProperty,
        FrameworkElement.MaxHeightProperty,
        FrameworkElement.MaxWidthProperty,
        FrameworkElement.MinHeightProperty,
        FrameworkElement.MinWidthProperty,
        UIElement.OpacityProperty,
        UIElement.SnapsToDevicePixelsProperty,
        FrameworkElement.UseLayoutRoundingProperty,
        FrameworkElement.VerticalAlignmentProperty,
        UIElement.VisibilityProperty,
        FrameworkElement.WidthProperty,
    };

    public static PropertiesReadPage Read(DependencyObject target, PropertiesReadRequest request, CancellationToken cancellationToken)
    {
        var items = new List<PropertyReadItem>(request.PageSize);
        foreach (var property in ReadableProperties)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AppliesTo(property, target)
                || (request.Filter is { } filter && property.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0))
            {
                continue;
            }

            if (items.Count == request.PageSize)
            {
                return new PropertiesReadPage(request.ElementHandle, items, partial: true);
            }

            var source = DependencyPropertyHelper.GetValueSource(target, property);
            var isDataBound = source.IsExpression && BindingOperations.IsDataBound(target, property);
            // Report metadata for animation and non-binding expressions without resolving their values.
            var value = source.IsAnimated || (source.IsExpression && !isDataBound)
                ? null
                : ToWireValue(target.GetValue(property));
            items.Add(new PropertyReadItem(property.Name, value, source.BaseValueSource.ToString(), !property.ReadOnly, isDataBound));
        }

        return new PropertiesReadPage(request.ElementHandle, items, partial: false);
    }

    // WPF adds UIElement3D as an owner of these existing registrations.
    private static bool AppliesTo(DependencyProperty property, DependencyObject target)
        => property.OwnerType.IsInstanceOfType(target)
           || (target is UIElement3D
               && (property == UIElement3D.IsEnabledProperty || property == UIElement3D.IsHitTestVisibleProperty
                   || property == UIElement3D.IsVisibleProperty || property == UIElement3D.VisibilityProperty));

    private static object? ToWireValue(object? value)
        => value switch
        {
            bool boolean => boolean,
            double number when !double.IsNaN(number) && !double.IsInfinity(number) => number,
            FlowDirection flowDirection => flowDirection.ToString(),
            HorizontalAlignment horizontalAlignment => horizontalAlignment.ToString(),
            VerticalAlignment verticalAlignment => verticalAlignment.ToString(),
            Visibility visibility => visibility.ToString(),
            _ => null,
        };
}
