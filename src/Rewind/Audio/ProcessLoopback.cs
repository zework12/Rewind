using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Rewind.Audio;

/// <summary>
/// Activates a WASAPI client on the "VAD\Process_Loopback" virtual device (Windows 10 2004+):
/// captures the audio of one process tree (include) or of everything except it (exclude).
/// </summary>
internal static class ProcessLoopback
{
    private const string VirtualDevice = "VAD\\Process_Loopback";
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    private const int ActivationTypeProcessLoopback = 1;
    private const ushort VtBlob = 65;

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode; // 0 = include tree, 1 = exclude tree
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariantBlob
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint CbSize;
        [FieldOffset(16)] public IntPtr PBlobData;
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource<IAudioClient> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IAudioClient> Task => _tcs.Task;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out var hr, out var unknown);
                if (hr != 0 || unknown is not IAudioClient client)
                    _tcs.TrySetException(new COMException("Process loopback activation failed", hr));
                else
                    _tcs.TrySetResult(client);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }
    }

    /// <summary>Returns an uninitialised NAudio AudioClient bound to the process loopback device.</summary>
    public static AudioClient Activate(int processId, bool includeTree, TimeSpan timeout)
    {
        var p = new AudioClientActivationParams
        {
            ActivationType = ActivationTypeProcessLoopback,
            TargetProcessId = (uint)processId,
            ProcessLoopbackMode = includeTree ? 0 : 1,
        };

        var paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AudioClientActivationParams>());
        var propPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(p, paramsPtr, false);
            var prop = new PropVariantBlob
            {
                Vt = VtBlob,
                CbSize = (uint)Marshal.SizeOf<AudioClientActivationParams>(),
                PBlobData = paramsPtr,
            };
            Marshal.StructureToPtr(prop, propPtr, false);

            var handler = new CompletionHandler();
            ActivateAudioInterfaceAsync(VirtualDevice, IidAudioClient, propPtr, handler, out var operation);
            try
            {
                if (!handler.Task.Wait(timeout))
                {
                    // Release a client that might still arrive after we gave up.
                    handler.Task.ContinueWith(t => Marshal.ReleaseComObject(t.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
                    throw new TimeoutException("Process loopback activation timed out");
                }
                return new AudioClient(handler.Task.Result);
            }
            finally
            {
                Marshal.ReleaseComObject(operation);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }
}
