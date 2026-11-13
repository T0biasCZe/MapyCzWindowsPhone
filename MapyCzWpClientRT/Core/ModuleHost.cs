using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Registry + lifecycle fan-out + overlay assembly - see PHONE-APP-PLAN.md "Staging" stage 0.
    /// Owns the list of modules; MapView owns turning IMapOverlay.CreateLayerVisual() results
    /// into actual band containers, since that's a UI-tree concern this class deliberately
    /// stays free of (keeps ModuleHost testable without a XAML tree at all).
    /// </summary>
    public sealed class ModuleHost
    {
        private readonly List<IMapModule> _modules = new List<IMapModule>();
        private readonly IModuleContext _context;

        public ModuleHost(IModuleContext context)
        {
            _context = context;
        }

        public IReadOnlyList<IMapModule> Modules => _modules;

        /// <summary>Registration order is startup order - see PHONE-APP-PLAN.md "Deliberately
        /// not doing": no assembly-scanning auto-discovery, this call list is the whole story.</summary>
        public void Register(IMapModule module)
        {
            _modules.Add(module);
            module.Initialize(_context);
        }

        public void NotifyViewChanged(MapViewState view)
        {
            foreach (var module in _modules)
            {
                try
                {
                    module.OnViewChanged(view);
                }
                catch (Exception ex)
                {
                    // A module's OnViewChanged runs on the UI thread and must not take the
                    // whole app down - log and keep going, same reasoning as the background
                    // runner's onFailure contract.
                    _context.Log.Error(module.Id, "OnViewChanged threw", ex);
                }
            }
        }
    }
}
