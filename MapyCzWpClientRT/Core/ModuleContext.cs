namespace MapyCzWpClientRT.Core
{
    /// <summary>Plain composition-only IModuleContext implementation - assembled once in
    /// MapPage.xaml.cs and handed to ModuleHost. Grows new fields only alongside a module that
    /// actually needs them (Http, Cache, Settings, Location, Bus, Pages are all real per
    /// PHONE-APP-PLAN.md but not wired up yet - nothing consumes them until a module does).</summary>
    public sealed class ModuleContext : IModuleContext
    {
        public IMapScene Scene { get; }
        public IMapViewTransform View { get; }
        public IBackgroundRunner Background { get; }
        public IDispatcher Ui { get; }
        public ILog Log { get; }
        public IModuleBus Bus { get; }

        public ModuleContext(IMapScene scene, IMapViewTransform view, IBackgroundRunner background, IDispatcher ui, ILog log, IModuleBus bus)
        {
            Scene = scene;
            View = view;
            Background = background;
            Ui = ui;
            Log = log;
            Bus = bus;
        }
    }
}
