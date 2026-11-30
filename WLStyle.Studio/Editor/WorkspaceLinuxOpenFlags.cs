using System.Runtime.InteropServices;

namespace WLStyle.Studio.Editor;

internal static class WorkspaceLinuxOpenFlags
{
    internal readonly record struct Values(int Directory, int NoFollow, int CloseOnExec, int Exclusive, int Create);

    internal static Values ForArchitecture(Architecture architecture) => architecture switch
    {
        Architecture.X64 => new(0x10000, 0x20000, 0x80000, 0x80, 0x40),
        Architecture.Arm64 => new(0x4000, 0x8000, 0x80000, 0x80, 0x40),
        _ => throw new EditorPathException("Linux descriptor operations are unsupported on this architecture.")
    };
}
