using System.Runtime.InteropServices;
using System.Text;

namespace SentinelDriver.Core.Services;

public sealed record DevNodeNativeInfo(
    bool Located,
    uint DevNodeStatus,
    uint ProblemCode,
    bool NeedsRestart,
    IReadOnlyList<string> ExtendedInfs,
    IReadOnlyList<string> Children,
    string ParentInstanceId = "");

public static class NativeCfgMgr32
{
    private const uint CR_SUCCESS = 0x00000000;
    private const uint CR_BUFFER_SMALL = 0x0000001A;
    private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
    public const uint DN_NEED_RESTART = 0x00000100;

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private static readonly DEVPROPKEY DEVPKEY_Device_DevNodeStatus = new()
    {
        fmtid = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"),
        pid = 2
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_ProblemCode = new()
    {
        fmtid = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"),
        pid = 3
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_Parent = new()
    {
        fmtid = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"),
        pid = 8
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_Children = new()
    {
        fmtid = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"),
        pid = 9
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_DriverExtendedInfs = new()
    {
        fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"),
        pid = 20
    };

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", SetLastError = false)]
    private static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    public static DevNodeNativeInfo QueryDevNode(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return new DevNodeNativeInfo(false, 0, 0, false, Array.Empty<string>(), Array.Empty<string>());

        try
        {
            uint cr = CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL);
            if (cr != CR_SUCCESS)
                return new DevNodeNativeInfo(false, 0, 0, false, Array.Empty<string>(), Array.Empty<string>());

            uint status = 0;
            uint problem = 0;
            if (CM_Get_DevNode_Status(out uint st, out uint prob, devInst, 0) == CR_SUCCESS)
            {
                status = st;
                problem = prob;
            }
            else
            {
                status = GetUInt32Property(devInst, DEVPKEY_Device_DevNodeStatus) ?? 0;
                problem = GetUInt32Property(devInst, DEVPKEY_Device_ProblemCode) ?? 0;
            }

            var extendedInfs = GetStringListProperty(devInst, DEVPKEY_Device_DriverExtendedInfs);
            var children = GetStringListProperty(devInst, DEVPKEY_Device_Children);
            var parentId = GetStringListProperty(devInst, DEVPKEY_Device_Parent).FirstOrDefault() ?? string.Empty;
            bool needsRestart = (status & DN_NEED_RESTART) != 0;

            return new DevNodeNativeInfo(true, status, problem, needsRestart, extendedInfs, children, parentId);
        }
        catch
        {
            return new DevNodeNativeInfo(false, 0, 0, false, Array.Empty<string>(), Array.Empty<string>());
        }
    }

    private static uint? GetUInt32Property(uint devInst, DEVPROPKEY key)
    {
        uint size = 4;
        var buffer = new byte[4];
        uint cr = CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0);
        if (cr == CR_SUCCESS && size >= 4)
            return BitConverter.ToUInt32(buffer, 0);
        return null;
    }

    private static IReadOnlyList<string> GetStringListProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 0;
        uint cr = CM_Get_DevNode_PropertyW(devInst, ref key, out _, null, ref size, 0);
        if (cr != CR_BUFFER_SMALL || size == 0)
            return Array.Empty<string>();

        var buffer = new byte[size];
        cr = CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0);
        if (cr != CR_SUCCESS)
            return Array.Empty<string>();

        string decoded = Encoding.Unicode.GetString(buffer, 0, (int)size);
        return decoded
            .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
