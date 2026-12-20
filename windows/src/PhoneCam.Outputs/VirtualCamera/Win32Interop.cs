using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PhoneCam.Outputs.VirtualCamera;

/// <summary>Uchwyt jądra zamykany przez CloseHandle.</summary>
internal sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public KernelHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => Win32Interop.CloseHandle(handle);
}

/// <summary>Minimalny zestaw funkcji Win32 do pamięci współdzielonej z deskryptorem bezpieczeństwa.</summary>
internal static partial class Win32Interop
{
    public const uint PageReadWrite = 0x04;
    public const uint FileMapRead = 0x0004;
    public const uint FileMapWrite = 0x0002;
    public const uint Synchronize = 0x00100000;
    public const uint MutexModifyState = 0x0001;
    public const uint WaitObject0 = 0x00000000;
    public const uint WaitAbandoned = 0x00000080;
    public const int ErrorAlreadyExists = 183;
    public const int ErrorAccessDenied = 5;
    public const int ErrorFileNotFound = 2;
    public const uint SddlRevision1 = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        public int InheritHandle;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial KernelHandle CreateMutex(ref SecurityAttributes attributes, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string name);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial KernelHandle OpenMutex(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReleaseMutex(KernelHandle mutex);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(KernelHandle handle, uint milliseconds);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileMappingW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial KernelHandle CreateFileMapping(nint file, ref SecurityAttributes attributes, uint protect,
        uint maximumSizeHigh, uint maximumSizeLow, string name);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenFileMappingW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial KernelHandle OpenFileMapping(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint MapViewOfFile(KernelHandle mapping, uint desiredAccess, uint offsetHigh, uint offsetLow, nuint bytesToMap);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnmapViewOfFile(nint baseAddress);

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out nint descriptor, nint descriptorSize);

    [LibraryImport("kernel32.dll")]
    public static partial nint LocalFree(nint memory);
}
