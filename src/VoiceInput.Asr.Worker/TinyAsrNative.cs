using System.Runtime.InteropServices;

namespace VoiceInput.Asr.Worker;

/// <summary>The C API of tinyasr (Telegram's on-device recognizer), loaded from the runtime folder of the app.</summary>
internal static class TinyAsrNative
{
    private const string LibraryName = "tinyasr";
    private static bool configured;
    private static nint libraryHandle;

    public static void Configure(string runtimeDirectory)
    {
        if (configured)
        {
            return;
        }

        var libraryPath = Path.Combine(Path.GetFullPath(runtimeDirectory), "tinyasr.dll");
        if (!File.Exists(libraryPath))
        {
            throw new FileNotFoundException("tinyasr.dll was not found.", libraryPath);
        }

        libraryHandle = NativeLibrary.Load(libraryPath);
        NativeLibrary.SetDllImportResolver(
            typeof(TinyAsrNative).Assembly,
            (name, _, _) => string.Equals(name, LibraryName, StringComparison.Ordinal) ? libraryHandle : nint.Zero);
        configured = true;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_version")]
    internal static extern uint Version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_load")]
    internal static extern nint Load(byte[] asr, nuint asrLength, byte[] vad, nuint vadLength, byte[] error, nuint errorLength);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_free")]
    internal static extern void Free(nint models);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_set_threads")]
    internal static extern void SetThreads(nint models, uint threads);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_lang_count")]
    internal static extern uint LanguageCount(nint models);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_lang")]
    internal static extern nint Language(nint models, uint index);

    [DllImport(
        LibraryName,
        CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "tinyasr_file_new",
        CharSet = CharSet.Ansi,
        BestFitMapping = false,
        ThrowOnUnmappableChar = true)]
    internal static extern nint FileNew(
        nint models,
        [In] float[] pcm,
        nuint sampleCount,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? languages,
        uint beam);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_file_next")]
    internal static extern nint FileNext(nint file);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "tinyasr_file_free")]
    internal static extern void FileFree(nint file);
}
