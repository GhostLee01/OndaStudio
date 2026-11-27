using System.Runtime.InteropServices;

namespace OndaStudio.Audio.Input;

/// <summary>
/// Registra el hilo de audio en el planificador multimedia de Windows (MMCSS, tarea "Pro Audio")
/// para que tenga prioridad y no se interrumpa cuando el sistema está ocupado.
/// </summary>
internal static partial class Mmcss
{
    [LibraryImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvRevertMmThreadCharacteristics(IntPtr handle);

    public static IDisposable Enter(string task = "Pro Audio")
    {
        uint index = 0;
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = AvSetMmThreadCharacteristics(task, ref index);
        }
        catch (DllNotFoundException)
        {
        }
        return new Scope(handle);
    }

    private sealed class Scope(IntPtr handle) : IDisposable
    {
        public void Dispose()
        {
            if (handle != IntPtr.Zero) AvRevertMmThreadCharacteristics(handle);
        }
    }
}
