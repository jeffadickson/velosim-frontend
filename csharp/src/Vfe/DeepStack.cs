using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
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

    // Starting a thread costs more than parsing a small file, so finished workers wait here for
    // the next caller. Callers in parallel each get their own.
    private static readonly ConcurrentBag<Worker> s_idle = [];

    [ThreadStatic]
    private static bool t_isDeep;

    /// <summary>Runs <paramref name="body"/> to completion, reusing the current thread when it is already deep.</summary>
    public static T Run<T>(Func<T> body)
    {
        if (t_isDeep) return body();

        T result = default!;
        if (!s_idle.TryTake(out var worker)) worker = new Worker();
        var failure = worker.Execute(() => result = body());
        if (s_idle.Count < Environment.ProcessorCount) s_idle.Add(worker);
        else worker.Stop();
        failure?.Throw();
        return result;
    }

    private sealed class Worker
    {
        private readonly SemaphoreSlim _start = new(0);
        private readonly SemaphoreSlim _done = new(0);
        private Action? _work;
        private ExceptionDispatchInfo? _failure;
        private CultureInfo _culture = CultureInfo.InvariantCulture;
        private CultureInfo _uiCulture = CultureInfo.InvariantCulture;

        public Worker() =>
            new Thread(Loop, StackBytes) { IsBackground = true, Name = "vfe-deep-stack" }.Start();

        public ExceptionDispatchInfo? Execute(Action work)
        {
            _work = work;
            _failure = null;
            _culture = CultureInfo.CurrentCulture;
            _uiCulture = CultureInfo.CurrentUICulture;
            _start.Release();
            _done.Wait();
            // An idle worker must not keep the last caller's trees alive.
            _work = null;
            var failure = _failure;
            _failure = null;
            return failure;
        }

        public void Stop() => _start.Release();

        private void Loop()
        {
            t_isDeep = true;
            while (true)
            {
                _start.Wait();
                if (_work is null) return;
                CultureInfo.CurrentCulture = _culture;
                CultureInfo.CurrentUICulture = _uiCulture;
                RunOne();
                _done.Release();
            }
        }

        // The delegate must live only in this frame. Called from Loop itself, it
        // stays in Loop's frame while the thread waits, and keeps the last design alive.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RunOne()
        {
            try { _work!(); }
            catch (Exception ex) { _failure = ExceptionDispatchInfo.Capture(ex); }
        }
    }
}
