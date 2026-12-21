namespace Python.Runtime;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;

using Python.Runtime.Native;

public static class Py
{
    public static IDisposable AllowThreads() => new AllowThreadsState();

    /// <summary>
    /// Releases the GIL for the lifetime of the returned scope if Python is initialized and the
    /// current thread holds the GIL; otherwise returns a no-op scope without acquiring the GIL.
    /// </summary>
    public static IDisposable AllowThreadsIfHeld()
    {
        if (!PythonEngine.IsInitialized || !Runtime.IsInitialized)
        {
            return NoOpDisposable.Instance;
        }

        unsafe
        {
            var current = Runtime.PyThreadState_GetUnchecked();
            if (current == null || current != Runtime.PyGILState_GetThisThreadState())
            {
                return NoOpDisposable.Instance;
            }
        }

        return new AllowThreadsState();
    }

    public static GILState GIL() => PythonEngine.DebugGIL ? new DebugGILState() : new GILState();

    public static PyModule CreateScope() => new();
    public static PyModule CreateScope(string name)
        => new(name ?? throw new ArgumentNullException(nameof(name)));

    public sealed class AllowThreadsState : IDisposable
    {
        private IntPtr ts = PythonEngine.BeginAllowThreads();
        public void Dispose()
        {
            var state = Interlocked.Exchange(ref ts, IntPtr.Zero);
            if (state != IntPtr.Zero)
            {
                PythonEngine.EndAllowThreads(state);
            }
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        internal static readonly NoOpDisposable Instance = new();
        public void Dispose()
        {
        }
    }

    public class GILState : IDisposable
    {
        // Tracks the runtime run for which this thread's PyThreadState has been pinned.
        // Native extensions built with pybind11 (e.g. matplotlib >= 3.10 _path/ft2font)
        // cache the PyThreadState pointer per OS thread and reuse it later; if the
        // outermost PyGILState_Release deletes the thread state, that cached pointer
        // dangles and the next native GIL acquire crashes with an access violation.
        // Pinning: one extra, never-released PyGILState_Ensure per thread keeps the
        // gilstate counter >= 1 so the thread state lives until engine shutdown.
        [ThreadStatic] private static int _pinnedOnRun;

        private readonly PyGILState state;
        private bool isDisposed;

        internal GILState()
        {
            state = PythonEngine.AcquireLock();

            var run = Runtime.GetRun();
            if (_pinnedOnRun != run)
            {
                _pinnedOnRun = run;
                Runtime.PyGILState_Ensure();
            }
        }

        public virtual void Dispose()
        {
            if (this.isDisposed) return;

            PythonEngine.ReleaseLock(state);
            GC.SuppressFinalize(this);
            this.isDisposed = true;
        }

        ~GILState()
        {
            throw new InvalidOperationException("GIL must always be released, and it must be released from the same thread that acquired it.");
        }
    }

    public class DebugGILState : GILState
    {
        readonly Thread owner;
        internal DebugGILState() : base()
        {
            this.owner = Thread.CurrentThread;
        }
        public override void Dispose()
        {
            if (this.owner != Thread.CurrentThread)
                throw new InvalidOperationException("GIL must always be released from the same thread, that acquired it");

            base.Dispose();
        }
    }

    public class KeywordArguments : PyDict
    {
        public KeywordArguments() : base()
        {
        }

        protected KeywordArguments(SerializationInfo info, StreamingContext context)
            : base(info, context) { }
    }

    public static KeywordArguments kw(params object?[] kv)
    {
        var dict = new KeywordArguments();
        if (kv.Length % 2 != 0)
        {
            throw new ArgumentException("Must have an equal number of keys and values");
        }
        for (var i = 0; i < kv.Length; i += 2)
        {
            var key = kv[i] as string;
            if (key is null)
                throw new ArgumentException("Keys must be non-null strings");

            BorrowedReference value;
            NewReference temp = default;
            if (kv[i + 1] is PyObject pyObj)
            {
                value = pyObj;
            }
            else
            {
                temp = Converter.ToPythonDetectType(kv[i + 1]);
                value = temp.Borrow();
            }
            using (temp)
            {
                if (Runtime.PyDict_SetItemString(dict, key, value) != 0)
                {
                    throw new ArgumentException(
                        string.Format("Cannot add key '{0}' to dictionary.", key),
                        innerException: PythonException.FetchCurrent());
                }
            }
        }
        return dict;
    }

    /// <summary>
    /// Given a module or package name, import the module and return the resulting object.
    /// </summary>
    /// <param name="name">Fully-qualified module or package name</param>
    public static PyObject Import(string name) => PyModule.Import(name);

    public static void SetArgv()
    {
        IEnumerable<string> args;
        try
        {
            args = Environment.GetCommandLineArgs();
        }
        catch (NotSupportedException)
        {
            args = Enumerable.Empty<string>();
        }

        SetArgv(
            new[] { "" }.Concat(
                Environment.GetCommandLineArgs().Skip(1)
            )
        );
    }

    public static void SetArgv(params string[] argv)
    {
        SetArgv(argv as IEnumerable<string>);
    }

    public static void SetArgv(IEnumerable<string> argv)
    {
        if (argv is null) throw new ArgumentNullException(nameof(argv));

        using (GIL())
        {
            string[] arr = argv.ToArray();
            Runtime.PySys_SetArgvEx(arr.Length, arr, 0);
            Runtime.CheckExceptionOccurred();
        }
    }

    public static void With(PyObject obj, Action<PyObject> Body)
    {
        if (obj is null) throw new ArgumentNullException(nameof(obj));
        if (Body is null) throw new ArgumentNullException(nameof(Body));

        // Behavior described here:
        // https://docs.python.org/2/reference/datamodel.html#with-statement-context-managers

        Exception? ex = null;
        PythonException? pyError = null;

        try
        {
            PyObject enterResult = obj.InvokeMethod("__enter__");

            Body(enterResult);
        }
        catch (PythonException e)
        {
            ex = pyError = e;
        }
        catch (Exception e)
        {
            ex = e;
            Exceptions.SetError(e);
            pyError = PythonException.FetchCurrentRaw();
        }

        PyObject type = pyError?.Type ?? PyObject.None;
        PyObject val = pyError?.Value ?? PyObject.None;
        PyObject traceBack = pyError?.Traceback ?? PyObject.None;

        var exitResult = obj.InvokeMethod("__exit__", type, val, traceBack);

        if (ex != null && !exitResult.IsTrue()) throw ex;
    }

    public static void With(PyObject obj, Action<dynamic> Body)
        => With(obj, (PyObject context) => Body(context));
}
