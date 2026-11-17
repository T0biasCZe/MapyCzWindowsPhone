using System;
using System.Threading.Tasks;
using Windows.UI.Core;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>Debug.WriteLine-backed ILog - mirrors SpikePageRT's Log() mirroring so device
    /// runs are copy-pasteable from the Output window (see PHONE-SPIKE-RESULTS.md).</summary>
    public sealed class DebugLog : ILog
    {
        public void Info(string moduleId, string message)
        {
            System.Diagnostics.Debug.WriteLine("[" + moduleId + "] " + message);
        }

        public void Error(string moduleId, string message, Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[" + moduleId + "] " + message + " - " + ex);
        }
    }

    /// <summary>IBackgroundRunner via Task.Run - confirmed working identically to the old
    /// Silverlight host (S8). The whole point of this wrapper over a raw Task.Run is the
    /// catch: an exception escaping a bare Task.Run is silently swallowed (HANDOFF invariant
    /// #1) - here it always reaches onFailure instead.</summary>
    public sealed class BackgroundRunner : IBackgroundRunner
    {
        private readonly ILog _log;

        public BackgroundRunner(ILog log)
        {
            _log = log;
        }

        public void Run(string what, Action body, Action<Exception> onFailure)
        {
            Task.Run(() =>
            {
                try
                {
                    body();
                }
                catch (Exception ex)
                {
                    _log.Error("Background", what + " failed", ex);
                    onFailure?.Invoke(ex);
                }
            });
        }
    }

    /// <summary>IDispatcher via CoreDispatcher.RunAsync - the wpa81-native marshal-to-UI-thread
    /// mechanism (Silverlight's equivalent was Dispatcher.BeginInvoke, see PHONE-APP-PLAN.md's
    /// Platform/ folder table).</summary>
    public sealed class PhoneDispatcher : IDispatcher
    {
        private readonly CoreDispatcher _dispatcher;

        public PhoneDispatcher(CoreDispatcher dispatcher)
        {
            _dispatcher = dispatcher;
        }

        public void RunOnUiThread(Action action)
        {
            // Fire-and-forget is fine here - RunOnUiThread's contract is "eventually runs on
            // the UI thread", not "completed by the time this call returns".
            // A throwing callback used to be an unhandled UI-thread exception (= the app closing when run
            // standalone). Log it and carry on instead.
            //
            // RunAsync itself throws once the window is gone (the app swiped away from the running-apps list while a background thread is still
            // finishing a tile or a request: a COMException / InvalidOperationException from the dead dispatcher). That is not an error worth
            // reporting - there is no UI left to update - so it is swallowed here instead of escaping into whatever background thread called us.
            try
            {
                var ignored = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    try { action(); }
                    catch (Exception ex) { CrashLog.Write("UI callback", ex); }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[PhoneDispatcher] UI thread unavailable (app closing?): " + ex.GetType().Name);
            }
        }
    }
}
