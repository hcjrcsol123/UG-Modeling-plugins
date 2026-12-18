using System.Collections.Generic;
using NxSketchMcp.M2;

// The first UG11 milestone provides the existing authenticated transport and
// dispatcher only. Refuse takeover until a native adapter can enforce the same
// model identity, revision and ownership contract as the full implementation.
public sealed class M2OpenModelAdapter : IM2ModelAdapter, IM2TransportOnlyAdapter
{
    private static M2ModelException Unavailable()
    {
        return new M2ModelException("UG11_MODEL_ADAPTER_UNAVAILABLE",
            "This UG11 bridge build supports transport diagnostics only; model takeover is not implemented.");
    }

    public M2ModelBinding Takeover(string path, string scope, string sessionEpoch, string loadInstanceId, int bindingEpoch)
    { throw Unavailable(); }

    public bool IsBindingCurrent(M2ModelBinding binding, out string reason)
    { reason = "UG11 model adapter is unavailable"; return false; }

    public Dictionary<string, object> GetSession(M2ModelBinding binding) { throw Unavailable(); }
    public Dictionary<string, object> InspectPart(M2ModelBinding binding) { throw Unavailable(); }
    public Dictionary<string, object> InspectSketch(M2ModelBinding binding, string sketchId) { throw Unavailable(); }
    public void Release(M2ModelBinding binding) { }
}
