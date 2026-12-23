using System.Globalization;
using System.Runtime.ExceptionServices;

namespace Vfe;

/// <summary>
/// Runs recursive syntax-tree work on a thread with a large, fixed stack. The parser bounds how
/// tall a tree can get, but a tree at that bound still needs far more stack than the 1 to 8 MB a
/// caller's thread has, and a .NET stack overflow ends the process without a diagnostic.
/// The stack is reserved address space, committed only as deep as the work goes.
/// </summary>
public static class DeepStack
{
    private static readonly int StackBytes = IntPtr.Size == 8 ? 256 << 20 : 64 << 20;

    [ThreadStatic]
    private static bool t_isDeep;

    /// <summary>Runs <paramref name="body"/> to completion, reusing the current thread when it is already deep.</summary>
    public static T Run<T>(Func<T> body)
    {
        if (t_isDeep) return body();

        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        var thread = new Thread(() =>
        {
            t_isDeep = true;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
            try { result = body(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }, StackBytes) { IsBackground = true, Name = "vfe-deep-stack" };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }
}
