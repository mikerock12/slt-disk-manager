using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Slt.AiBridge;

internal static class Dpapi
{
    private const int UiForbidden = 1;

    public static byte[] Protect(byte[] clear, byte[]? entropy = null) => Transform(clear, entropy, true);
    public static byte[] Unprotect(byte[] protectedBytes, byte[]? entropy = null) => Transform(protectedBytes, entropy, false);

    private static byte[] Transform(byte[] input, byte[]? entropy, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        var entropyDataPointer = IntPtr.Zero;
        var entropyBlobPointer = IntPtr.Zero;
        var output = default(DataBlob);
        try
        {
            Marshal.Copy(input, 0, inputPointer, input.Length);
            var inputBlob = new DataBlob(input.Length, inputPointer);
            var entropyPointerForCall = IntPtr.Zero;
            if (entropy is not null)
            {
                entropyDataPointer = Marshal.AllocHGlobal(entropy.Length);
                Marshal.Copy(entropy, 0, entropyDataPointer, entropy.Length);
                entropyBlobPointer = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
                Marshal.StructureToPtr(new DataBlob(entropy.Length, entropyDataPointer), entropyBlobPointer, false);
                entropyPointerForCall = entropyBlobPointer;
            }
            var success = protect
                ? CryptProtectData(ref inputBlob, null, entropyPointerForCall, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, entropyPointerForCall, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!success) throw new CryptographicException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, output.Length);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            ZeroAndFree(inputPointer, input.Length);
            if (entropyDataPointer != IntPtr.Zero) ZeroAndFree(entropyDataPointer, entropy?.Length ?? 0);
            if (entropyBlobPointer != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPointer);
        }
    }

    private static void ZeroAndFree(IntPtr pointer, int length)
    {
        if (length > 0) Marshal.Copy(new byte[length], 0, pointer, length);
        Marshal.FreeHGlobal(pointer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob(int length, IntPtr data)
    {
        public int Length = length;
        public IntPtr Data = data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr optionalEntropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr optionalEntropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
