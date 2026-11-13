using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;

// The Blank Application template is documented at http://go.microsoft.com/fwlink/?LinkId=391641

namespace MapyCzWpClientRT
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public sealed partial class App : Application
    {
        private TransitionCollection transitions;

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            this.InitializeComponent();
            this.Suspending += this.OnSuspending;

            // Standalone runs have no debugger to show why the app died: record any unhandled exception to
            // crash.log (Settings shows it) and keep running instead of closing the app. A lost icon or tile
            // is much better than a crash; the log says what to fix.
            this.UnhandledException += (s, e) =>
            {
                MapyCzWpClientRT.Platform.CrashLog.Write("UnhandledException: " + e.Message, e.Exception);
                e.Handled = true;
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                MapyCzWpClientRT.Platform.CrashLog.Write("UnobservedTaskException", e.Exception);
                e.SetObserved();
            };
        }

        /// <summary>
        /// Invoked when the application is launched normally by the end user.  Other entry points
        /// will be used when the application is launched to open a specific file, to display
        /// search results, and so forth.
        /// </summary>
        /// <param name="e">Details about the launch request and process.</param>
        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
#if DEBUG
            if (System.Diagnostics.Debugger.IsAttached)
            {
                this.DebugSettings.EnableFrameRateCounter = true;
            }
#endif

            // Hide the system status bar (signal/battery/clock) - it otherwise reserves space
            // at the top of the screen and pushes MapView's own custom top bar down below it.
            // Fire-and-forget: HideAsync's Task result isn't needed, and OnLaunched isn't async.
            var statusBar = Windows.UI.ViewManagement.StatusBar.GetForCurrentView();
            if (statusBar != null)
            {
                var ignored = statusBar.HideAsync();
            }

            // The phone's physical/hardware back button is UNHANDLED by default on this
            // platform - Frame does NOT wire itself up to it automatically the way a Page's
            // own in-app back arrow might suggest, so with nothing subscribed here the OS's
            // default fallback (exit the app) fires even when rootFrame.CanGoBack is true -
            // exactly the reported "Settings -> hardware back closes the app instead of
            // returning to the map" bug. Subscribed once, app-wide, here rather than per-page.
            Windows.Phone.UI.Input.HardwareButtons.BackPressed += HardwareButtons_BackPressed;

            Frame rootFrame = Window.Current.Content as Frame;

            // Do not repeat app initialization when the Window already has content,
            // just ensure that the window is active
            if (rootFrame == null)
            {
                // Create a Frame to act as the navigation context and navigate to the first page
                rootFrame = new Frame();

                // TODO: change this value to a cache size that is appropriate for your application
                rootFrame.CacheSize = 1;

                // Set the default language
                rootFrame.Language = Windows.Globalization.ApplicationLanguages.Languages[0];

                if (e.PreviousExecutionState == ApplicationExecutionState.Terminated)
                {
                    // TODO: Load state from previously suspended application
                }

                // Place the frame in the current Window
                Window.Current.Content = rootFrame;
            }

            if (rootFrame.Content == null)
            {
                // Removes the turnstile navigation for startup.
                if (rootFrame.ContentTransitions != null)
                {
                    this.transitions = new TransitionCollection();
                    foreach (var c in rootFrame.ContentTransitions)
                    {
                        this.transitions.Add(c);
                    }
                }

                rootFrame.ContentTransitions = null;
                rootFrame.Navigated += this.RootFrame_FirstNavigated;

                // See HardwareButtons_BackPressed's own doc comment - clears _backNavigationPending
                // the moment a triggered GoBack() actually finishes (the new page's Loaded/
                // rendered, not just its BackStack bookkeeping, which updates synchronously well
                // before that), covering however long that genuinely takes rather than a fixed
                // guessed duration.
                rootFrame.Navigated += (s, args) => { _backNavigationPending = false; };

                // When the navigation stack isn't restored navigate to the first page,
                // configuring the new page by passing required information as a navigation
                // parameter
                // Real entry page as of Stage 0/1 - see br4-research/PHONE-APP-PLAN.md's
                // staging table. SpikePageRT (the Phase P harness) is still reachable via
                // MapPage's "spikes" button for device smoke-testing.
                if (!rootFrame.Navigate(typeof(MapyCzWpClientRT.Pages.MapPage), e.Arguments))
                {
                    throw new Exception("Failed to create initial page");
                }
            }

            // Ensure the current window is active
            Window.Current.Activate();
        }

        /// <summary>
        /// Restores the content transitions after the app has launched.
        /// </summary>
        /// <param name="sender">The object where the handler is attached.</param>
        /// <param name="e">Details about the navigation event.</param>
        private void RootFrame_FirstNavigated(object sender, NavigationEventArgs e)
        {
            var rootFrame = sender as Frame;
            rootFrame.ContentTransitions = this.transitions ?? new TransitionCollection() { new NavigationThemeTransition() };
            rootFrame.Navigated -= this.RootFrame_FirstNavigated;
        }

        /// <summary>True from the moment HardwareButtons_BackPressed itself calls GoBack() until
        /// rootFrame.Navigated actually fires for it (cleared by the handler wired up alongside
        /// RootFrame_FirstNavigated above). Safety valve below - see that field's own doc
        /// comment - covers the case Navigated somehow never fires.</summary>
        private bool _backNavigationPending;
        private DateTime _backNavigationStartedAtUtc;

        /// <summary>An earlier version of this fix used a fixed 800ms debounce instead of this
        /// flag - too short: on a real device, MapPage's OWN reconstruction (see
        /// HardwareButtons_BackPressed's own doc comment for why it's slow) can genuinely take
        /// well over a second, so 800ms had already elapsed by the time a user's impatient
        /// second press landed, and it fell straight through to the OS's exit-the-app default -
        /// the exact bug being fixed, just delayed rather than avoided. Tying the swallow window
        /// to the ACTUAL rootFrame.Navigated completion event instead of a guessed duration
        /// means it covers however long a real device's navigation genuinely takes, however
        /// long that is. This timeout is only a fallback in case Navigated is somehow never
        /// raised for a triggered GoBack (a stuck _backNavigationPending=true would otherwise
        /// swallow every future back press for the rest of the app's life) - HANDOFF invariant
        /// #1's own "background work must reset its own state on failure" reasoning, applied
        /// here to a navigation instead of a background task.</summary>
        private static readonly TimeSpan BackNavigationSafetyValve = TimeSpan.FromSeconds(5);

        /// <summary>Go back within the app (e.g. Settings -> Map) instead of letting the OS's
        /// unhandled-back-button default (exit the app) fire - set Handled=true whenever the
        /// Frame actually has somewhere to go back to.
        ///
        /// On the root page (MapPage, nowhere left to go back to) this ALSO sets Handled=true,
        /// deliberately NOT falling through to the OS default of exiting the app - per explicit
        /// request: there's no real use case for hardware-back-to-quit on the map (the Windows
        /// button already covers "go to the home screen"), so a back press there now just does
        /// nothing instead of closing the app - a common, real annoyance being just one
        /// accidental extra press away, especially right after the debounce scenario documented
        /// on _backNavigationPending below (an impatient double-press used to exit the app
        /// entirely; now neither press does anything once back on the root).
        ///
        /// Real reported bug: MapPage has no NavigationCacheMode set, so every GoBack() to it
        /// re-runs its full constructor (module array, RTTileStore, etc.) - genuinely slow
        /// enough that an impatient second hardware-back press can land BEFORE that finishes,
        /// by which point rootFrame.CanGoBack is already false (GoBack()'s BackStack bookkeeping
        /// updates synchronously, well before the new page actually finishes rendering - we're
        /// logically back on the root long before it's visually true). That second press then
        /// fell through to this method's own "leave unhandled on the root page" branch, i.e. the
        /// OS default: exit the whole app - not what the user wanted, they'd already gotten the
        /// navigation they asked for once. _backNavigationPending swallows any back press that
        /// lands while a GoBack this method itself just triggered hasn't actually finished yet
        /// (see that field's own doc comment for why this is tied to the real Navigated event,
        /// not a guessed fixed delay) - a genuine "go back to the root, then immediately want to
        /// exit" double-press has no real use case here (a single back press at the root already
        /// exits), so there's nothing legitimate this could be suppressing.</summary>
        private void HardwareButtons_BackPressed(object sender, Windows.Phone.UI.Input.BackPressedEventArgs e)
        {
            var rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null) return;

            // The current page gets first refusal - see IBackPressOverride's own doc comment
            // for why a page can't reliably do this via its own separate BackPressed
            // subscription instead. Checked before _backNavigationPending too: a page consuming
            // its own back press (e.g. closing an overlay) is not a Frame navigation at all, so
            // it has nothing to do with a GoBack() that might still be in flight.
            var overridable = rootFrame.Content as IBackPressOverride;
            if (overridable != null && overridable.TryHandleBackPress())
            {
                e.Handled = true;
                return;
            }

            if (_backNavigationPending)
            {
                if (DateTime.UtcNow - _backNavigationStartedAtUtc < BackNavigationSafetyValve)
                {
                    e.Handled = true; // the GoBack we triggered hasn't finished rendering yet - swallow the impatient repeat
                    return;
                }
                _backNavigationPending = false; // safety valve tripped - Navigated never fired; don't stay stuck forever
            }

            if (rootFrame.CanGoBack)
            {
                e.Handled = true;
                _backNavigationPending = true;
                _backNavigationStartedAtUtc = DateTime.UtcNow;
                rootFrame.GoBack();
                return;
            }

            // Nowhere left to go back to - the root page IS MapPage. Handled=true here (not the
            // default false) is what actually implements "back does nothing on the map" - see
            // this method's own doc comment.
            e.Handled = true;
        }

        /// <summary>
        /// Invoked when application execution is being suspended.  Application state is saved
        /// without knowing whether the application will be terminated or resumed with the contents
        /// of memory still intact.
        /// </summary>
        /// <param name="sender">The source of the suspend request.</param>
        /// <param name="e">Details about the suspend request.</param>
        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();

            // TODO: Save application state and stop any background activity
            deferral.Complete();
        }
    }
}