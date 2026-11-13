using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// A Dictionary&lt;Type,object&gt;, not a DI container - see PHONE-APP-PLAN.md
    /// "ServiceRegistry, not a DI container". Reflection-based containers cost startup time
    /// that matters on this hardware; nothing here needs more than singleton registration.
    /// </summary>
    public sealed class ServiceRegistry
    {
        private readonly Dictionary<Type, object> _services = new Dictionary<Type, object>();

        public void Register<T>(T instance)
        {
            _services[typeof(T)] = instance;
        }

        public T Resolve<T>()
        {
            object value;
            if (!_services.TryGetValue(typeof(T), out value))
                throw new InvalidOperationException("Service not registered: " + typeof(T).FullName);
            return (T)value;
        }
    }
}
