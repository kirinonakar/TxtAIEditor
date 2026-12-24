using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TxtAIEditor.Controls
{
    // Output pages vary widely in height (1 line up to MaxPageLines). The default
    // virtualizing StackLayout estimates unrealized page heights from the average
    // realized page, so ScrollableHeight keeps changing while scrolling, the
    // ScrollViewer clamps the offset back up, and the last page is never reached.
    // Realizing every page keeps the scroll extent exact.
    internal sealed class AgentOutputStackLayout : NonVirtualizingLayout
    {
        protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
        {
            double height = 0;
            foreach (UIElement child in context.Children)
            {
                child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                height += child.DesiredSize.Height;
            }

            return new Size(availableSize.Width, height);
        }

        protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
        {
            double offset = 0;
            foreach (UIElement child in context.Children)
            {
                double height = child.DesiredSize.Height;
                child.Arrange(new Rect(0, offset, finalSize.Width, height));
                offset += height;
            }

            return finalSize;
        }
    }
}
