using Avalonia;
using Avalonia.Threading;

namespace OpenUtau.App.Controls {
    /// <summary>
    /// Coalesces multiple InvalidateVisual requests into one per UI frame.
    /// </summary>
    static class CoalescedInvalidate {
        public static void Request(Visual visual) {
            if (visual.GetValue(PendingProperty)) {
                return;
            }
            visual.SetValue(PendingProperty, true);
            Dispatcher.UIThread.Post(() => {
                visual.SetValue(PendingProperty, false);
                visual.InvalidateVisual();
            }, DispatcherPriority.Render);
        }

        static readonly AttachedProperty<bool> PendingProperty =
            AvaloniaProperty.RegisterAttached<Visual, bool>(
                "CoalescedInvalidatePending", typeof(CoalescedInvalidate));
    }
}
