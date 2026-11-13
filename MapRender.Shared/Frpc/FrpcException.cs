using System;

namespace MapRender.Frpc {
    /// <summary>Thrown when a byte buffer isn't valid FRPC (bad magic, truncated data, unknown type tag, ...).</summary>
    public class FrpcParseException : Exception {
        public FrpcParseException(string message) : base(message) { }
    }

    /// <summary>Thrown when the server answers with an FRPC "Fault" message instead of a Response.</summary>
    public class FrpcFaultException : Exception {
        public long FaultCode { get; private set; }

        public FrpcFaultException(long faultCode, string message) : base(message) {
            FaultCode = faultCode;
        }
    }
}
