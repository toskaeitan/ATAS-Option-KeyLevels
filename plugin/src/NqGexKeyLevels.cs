using System.ComponentModel;

// Retain the old serialized type so saved workspaces can load through the unified indicator.
namespace TT.Atas
{
    [Browsable(false)]
    internal sealed class NqGexKeyLevels : TtGexKeyLevels
    {
        public NqGexKeyLevels() { }
    }
}
