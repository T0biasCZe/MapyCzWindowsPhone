using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Core
{
    /// <summary>Module-to-module communication - see PHONE-APP-PLAN.md "Module-to-module
    /// communication". A dumb dictionary of delegate lists on purpose: no reflection scanning,
    /// no weak references, no async dispatch - this is a phone, and messages are few.</summary>
    public interface IModuleBus
    {
        void Publish<T>(T message);
        void Subscribe<T>(Action<T> handler);
    }

    public sealed class ModuleBus : IModuleBus
    {
        private readonly Dictionary<Type, List<object>> _handlers = new Dictionary<Type, List<object>>();

        public void Publish<T>(T message)
        {
            List<object> handlers;
            if (!_handlers.TryGetValue(typeof(T), out handlers)) return;

            // Copy before iterating - a handler that subscribes/unsubscribes in reaction to
            // this message must not corrupt the list being walked.
            foreach (var handler in handlers.ToArray())
                ((Action<T>)handler)(message);
        }

        public void Subscribe<T>(Action<T> handler)
        {
            List<object> handlers;
            if (!_handlers.TryGetValue(typeof(T), out handlers))
            {
                handlers = new List<object>();
                _handlers[typeof(T)] = handlers;
            }
            handlers.Add(handler);
        }
    }
}
