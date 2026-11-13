namespace MapyCzWpClientRT
{
    /// <summary>Implemented by a Page that wants first refusal on the hardware back button
    /// before App's own Frame.GoBack()-or-do-nothing-on-root default fires - see App.xaml.cs's
    /// HardwareButtons_BackPressed, which checks Frame.Content for this interface before doing
    /// anything else. A plain per-page BackPressed subscription can't do this reliably: App
    /// subscribes to the platform's own HardwareButtons.BackPressed once at startup, and EVERY
    /// subscriber to that event runs on every press regardless of what an earlier one did to
    /// e.Handled (it isn't a routed/bubbling XAML event - Handled is only read AFTER every
    /// subscriber has run, to decide the OS's own fallback) - if App subscribed first, its
    /// GoBack() would already have fired before a page's own later subscription got a turn.
    /// Checking this interface directly, before App's own back-stack logic runs at all, avoids
    /// that ordering problem entirely.
    ///
    /// Return true to consume the press (e.g. close an in-page overlay, as PlaceGalleryPage does
    /// for its own fullscreen photo viewer) instead of navigating away a whole page; return
    /// false (or don't implement this interface at all) to fall through to the normal
    /// GoBack()-or-do-nothing-on-root behaviour.</summary>
    public interface IBackPressOverride
    {
        bool TryHandleBackPress();
    }
}
