namespace Python.EmbeddingTest
{
    using System;
    using System.Diagnostics;
    using System.Text;
    using System.Threading;
    using NUnit.Framework;
    using Python.Runtime;

    public class TestGILState
    {
        /// <summary>
        /// Ensure, that calling <see cref="Py.GILState.Dispose"/> multiple times is safe
        /// </summary>
        [Test]
        public void CanDisposeMultipleTimes()
        {
            using (var gilState = Py.GIL())
            {
                for(int i = 0; i < 50; i++)
                    gilState.Dispose();
            }
        }

        /// <summary>
        /// The thread's PyThreadState must survive between GIL scopes. Native extensions
        /// built with pybind11 (e.g. matplotlib >= 3.10 _path/ft2font) cache the pointer
        /// per OS thread and crash with an access violation if a later scope runs after
        /// the thread state was deleted. threading.local values live in the thread state
        /// dictionary, so they survive a second scope only if the thread state did.
        /// </summary>
        [Test]
        public void ThreadStateIsPreservedBetweenGILScopes()
        {
            var result = 0;
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    PyModule scope;
                    using (Py.GIL())
                    {
                        scope = Py.CreateScope();
                        scope.Exec("import threading\nlocal = threading.local()\nlocal.value = 42");
                    }
                    using (Py.GIL())
                    using (scope)
                    {
                        using var value = scope.Eval("getattr(local, 'value', -1)");
                        result = value.As<int>();
                    }
                }
                catch (Exception e)
                {
                    error = e;
                }
            });
            // the fixture initializes the engine with the GIL held on this thread:
            // release it so the worker thread can acquire it
            var ts = PythonEngine.BeginAllowThreads();
            try
            {
                thread.Start();
                thread.Join();
            }
            finally
            {
                PythonEngine.EndAllowThreads(ts);
            }

            Assert.IsNull(error);
            Assert.AreEqual(42, result);
        }

        [Test]
        public void AllowThreadsIfHeldReleasesAndRestoresGilWhenOwned()
        {
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());

            var otherThreadRan = false;
            Exception error = null;

            using (Py.AllowThreadsIfHeld())
            {
                Assert.IsFalse(DebugUtil.HaveInterpreterLock());

                // Nested call while GIL is already released must be a no-op
                using (Py.AllowThreadsIfHeld())
                {
                    Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                }
                Assert.IsFalse(DebugUtil.HaveInterpreterLock());

                var otherThread = new Thread(() =>
                {
                    try
                    {
                        using (Py.GIL())
                        using (var value = PythonEngine.Eval("21 + 21"))
                        {
                            otherThreadRan = value.As<int>() == 42;
                        }
                    }
                    catch (Exception e)
                    {
                        error = e;
                    }
                });

                otherThread.Start();
                Assert.IsTrue(otherThread.Join(TimeSpan.FromSeconds(5)), "Other thread could not acquire GIL while released");
            }

            Assert.IsNull(error);
            Assert.IsTrue(otherThreadRan);
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());
        }

        [Test]
        public void AllowThreadsIfHeldRestoresGilOnExceptionAndDoubleDispose()
        {
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());

            Assert.Throws<InvalidOperationException>(() =>
            {
                using (Py.AllowThreadsIfHeld())
                {
                    Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                    throw new InvalidOperationException("boom");
                }
            });

            Assert.IsTrue(DebugUtil.HaveInterpreterLock());

            var scope = Py.AllowThreadsIfHeld();
            Assert.IsFalse(DebugUtil.HaveInterpreterLock());
            scope.Dispose();
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());
            scope.Dispose();
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());
        }

        [Test]
        public void AllowThreadsIfHeldAllowsReacquiringGilInsideScope()
        {
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());

            var evalResult = 0;
            using (Py.AllowThreadsIfHeld())
            {
                Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                using (Py.GIL())
                {
                    Assert.IsTrue(DebugUtil.HaveInterpreterLock());
                    using var value = PythonEngine.Eval("6 * 7");
                    evalResult = value.As<int>();
                }
                Assert.IsFalse(DebugUtil.HaveInterpreterLock());
            }

            Assert.AreEqual(42, evalResult);
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());
        }

        [Test]
        public void AllowThreadsIfHeldIsNoOpWithoutOwnershipEvenWhenAnotherThreadHoldsGil()
        {
            // This thread holds the GIL throughout the test; a separate thread that does NOT
            // hold the GIL must treat AllowThreadsIfHeld() as an immediate no-op without
            // blocking on this thread's GIL.
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());

            Exception error = null;
            var completedWhileOtherHoldsGil = false;

            var thread = new Thread(() =>
            {
                try
                {
                    Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                    using (Py.AllowThreadsIfHeld())
                    {
                        Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                    }
                    Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                    completedWhileOtherHoldsGil = true;
                }
                catch (Exception e)
                {
                    error = e;
                }
            });

            thread.Start();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(5)), "Non-GIL thread blocked on unrelated GIL holder");
            Assert.IsNull(error);
            Assert.IsTrue(completedWhileOtherHoldsGil);
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());
        }

        [Test]
        public void AllowThreadsIfHeldIsNoOpWhenNoThreadHoldsGil()
        {
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());

            Exception error = null;
            var completed = false;

            using (Py.AllowThreads())
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                        using (Py.AllowThreadsIfHeld())
                        {
                            Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                        }
                        Assert.IsFalse(DebugUtil.HaveInterpreterLock());
                        completed = true;
                    }
                    catch (Exception e)
                    {
                        error = e;
                    }
                });

                thread.Start();
                Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(5)));
            }

            Assert.IsNull(error);
            Assert.IsTrue(completed);
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());
        }

        public class PropertyWithConditionalAllowThreads
        {
            public bool OtherThreadRan { get; private set; }
            public Exception WorkerError { get; private set; }

            public int Value
            {
                get
                {
                    using (Py.AllowThreadsIfHeld())
                    {
                        var worker = new Thread(() =>
                        {
                            try
                            {
                                using (Py.GIL())
                                using (var pyVal = PythonEngine.Eval("100 + 23"))
                                {
                                    OtherThreadRan = pyVal.As<int>() == 123;
                                }
                            }
                            catch (Exception e)
                            {
                                WorkerError = e;
                            }
                        });
                        worker.Start();
                        if (!worker.Join(TimeSpan.FromSeconds(5)))
                        {
                            throw new TimeoutException("Worker thread deadlocked waiting for GIL");
                        }
                    }

                    return 123;
                }
            }
        }

        [Test]
        public void AllowThreadsIfHeldReleasesGilInsidePropertyGetterCalledFromPython()
        {
            var target = new PropertyWithConditionalAllowThreads();
            using var scope = Py.CreateScope();
            scope.Set("target", target);
            using var result = scope.Eval("target.Value");

            Assert.IsNull(target.WorkerError);
            Assert.IsTrue(target.OtherThreadRan);
            Assert.AreEqual(123, result.As<int>());
            Assert.IsTrue(DebugUtil.HaveInterpreterLock());
        }

        [Test]
        public void AllowThreadsIfHeldIsNoOpAfterSubinterpreterDestroyedInIsolatedProcess()
        {
            RunInIsolatedChildProcess("subinterpreter-allow-threads-if-held", TimeSpan.FromSeconds(15));
        }

        [Test]
        public void AllowThreadsIfHeldDisposingThroughAliasIsOneTimeInIsolatedProcess()
        {
            RunInIsolatedChildProcess("double-dispose-alias", TimeSpan.FromSeconds(15));
        }

        private static void RunInIsolatedChildProcess(string mode, TimeSpan timeout)
        {
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (string.IsNullOrEmpty(dotnet))
            {
                dotnet = "dotnet";
            }

            var assemblyPath = typeof(TestGILState).Assembly.Location;
            var startInfo = new ProcessStartInfo
            {
                FileName = dotnet,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("exec");
            startInfo.ArgumentList.Add(assemblyPath);
            startInfo.ArgumentList.Add(mode);

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

            Assert.IsTrue(process.Start(), "Failed to start isolated child test process");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // best effort
                }
                Assert.Fail($"Isolated child process '{mode}' timed out after {timeout.TotalSeconds:F1}s.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
            }

            // Flush async output streams
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode,
                $"Isolated child process '{mode}' failed with exit code {process.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        }

        internal static void RunSubinterpreterAllowThreadsIfHeldChild()
        {
            PythonEngine.Initialize();
            try
            {
                // Create and destroy a subinterpreter, which permanently disables CPython's
                // gilstate.check_enabled flag (making PyGILState_Check() unconditionally return 1).
                PythonEngine.Exec(
                    "try:\n" +
                    "    import _interpreters as _sub\n" +
                    "except ImportError:\n" +
                    "    import _xxsubinterpreters as _sub\n" +
                    "_sid = _sub.create()\n" +
                    "_sub.destroy(_sid)\n");

                // Warm up a managed thread that previously acquired and released the GIL (pinned tstate)
                using var pinnedReady = new ManualResetEventSlim(false);
                using var checkWhileMainHoldsGil = new ManualResetEventSlim(false);
                using var checkedWhileMainHoldsGil = new ManualResetEventSlim(false);
                using var checkWhenNobodyHoldsGil = new ManualResetEventSlim(false);
                Exception pinnedError = null;
                var pinnedThread = new Thread(() =>
                {
                    try
                    {
                        using (Py.GIL())
                        using (var val = PythonEngine.Eval("1 + 1"))
                        {
                            if (val.As<int>() != 2) throw new InvalidOperationException("unexpected eval result");
                        }
                        pinnedReady.Set();

                        if (!checkWhileMainHoldsGil.Wait(TimeSpan.FromSeconds(5)))
                        {
                            throw new TimeoutException("Timed out waiting to check while main holds GIL");
                        }
                        // Main holds GIL; this thread does NOT (but has a non-null pinned autoTSSkey tstate)
                        using (Py.AllowThreadsIfHeld())
                        {
                        }
                        checkedWhileMainHoldsGil.Set();

                        if (!checkWhenNobodyHoldsGil.Wait(TimeSpan.FromSeconds(5)))
                        {
                            throw new TimeoutException("Timed out waiting to check when no thread holds GIL");
                        }
                        // Nobody holds GIL; this thread has a non-null pinned autoTSSkey tstate
                        using (Py.AllowThreadsIfHeld())
                        {
                        }
                    }
                    catch (Exception e)
                    {
                        pinnedError = e;
                    }
                });

                var ts = PythonEngine.BeginAllowThreads();
                try
                {
                    pinnedThread.Start();
                    if (!pinnedReady.Wait(TimeSpan.FromSeconds(5)))
                    {
                        throw new TimeoutException("Pinned thread did not initialize");
                    }
                }
                finally
                {
                    PythonEngine.EndAllowThreads(ts);
                }

                // 1. Main holds GIL: both a fresh managed thread and the pinned non-GIL thread must be no-ops
                RunOnNewThread(() =>
                {
                    using (Py.AllowThreadsIfHeld())
                    {
                    }
                });
                checkWhileMainHoldsGil.Set();
                if (!checkedWhileMainHoldsGil.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Pinned non-GIL thread blocked while main held GIL");
                }

                // 2. Nobody holds GIL: both a fresh managed thread and the pinned non-GIL thread must be no-ops
                //    (previously aborted with SIGABRT / exit 134 in PyEval_SaveThread).
                ts = PythonEngine.BeginAllowThreads();
                try
                {
                    RunOnNewThread(() =>
                    {
                        using (Py.AllowThreadsIfHeld())
                        {
                        }
                    });
                    checkWhenNobodyHoldsGil.Set();
                    if (!pinnedThread.Join(TimeSpan.FromSeconds(5)))
                    {
                        throw new TimeoutException("Pinned thread timed out when no thread held GIL");
                    }
                }
                finally
                {
                    PythonEngine.EndAllowThreads(ts);
                }

                if (pinnedError != null)
                {
                    throw pinnedError;
                }

                // 3. When the caller DOES hold the GIL after subinterpreter destruction, AllowThreadsIfHeld
                //    must still release and restore it cleanly.
                var workerRan = false;
                using (Py.AllowThreadsIfHeld())
                {
                    RunOnNewThread(() =>
                    {
                        using (Py.GIL())
                        using (var val = PythonEngine.Eval("20 + 22"))
                        {
                            workerRan = val.As<int>() == 42;
                        }
                    });
                }

                if (!workerRan)
                {
                    throw new InvalidOperationException("Worker thread could not acquire GIL inside AllowThreadsIfHeld after subinterpreter");
                }

                using var postVal = PythonEngine.Eval("40 + 2");
                if (postVal.As<int>() != 42)
                {
                    throw new InvalidOperationException("GIL was not restored after AllowThreadsIfHeld");
                }
            }
            finally
            {
                PythonEngine.Shutdown();
            }
        }

        internal static void RunDoubleDisposeAliasChild()
        {
            PythonEngine.Initialize();
            try
            {
                var scope = Py.AllowThreadsIfHeld();
                IDisposable alias = scope;
                alias.Dispose();
                scope.Dispose();

                var scope2 = Py.AllowThreadsIfHeld();
                IDisposable alias2 = scope2;
                scope2.Dispose();
                alias2.Dispose();

                var raw = Py.AllowThreads();
                IDisposable rawAlias = raw;
                rawAlias.Dispose();
                raw.Dispose();

                using (var outer = Py.AllowThreadsIfHeld())
                {
                    using (Py.GIL())
                    {
                        var inner = Py.AllowThreadsIfHeld();
                        IDisposable innerAlias = inner;
                        innerAlias.Dispose();
                        inner.Dispose();
                    }
                    outer.Dispose();
                }

                using var val = PythonEngine.Eval("21 + 21");
                if (val.As<int>() != 42)
                {
                    throw new InvalidOperationException("GIL not held after alias double-dispose");
                }
            }
            finally
            {
                PythonEngine.Shutdown();
            }
        }

        private static void RunOnNewThread(Action action)
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    error = e;
                }
            });
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Worker thread did not finish within 5s");
            }
            if (error != null)
            {
                throw error;
            }
        }

        [OneTimeSetUp]
        public void SetUp()
        {
            PythonEngine.Initialize();
        }

        [OneTimeTearDown]
        public void Dispose()
        {
            PythonEngine.Shutdown();
        }
    }

    internal static class EmbeddingTestEntryPoint
    {
        public static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                return 0;
            }

            try
            {
                switch (args[0])
                {
                    case "subinterpreter-allow-threads-if-held":
                        TestGILState.RunSubinterpreterAllowThreadsIfHeldChild();
                        return 0;
                    case "double-dispose-alias":
                        TestGILState.RunDoubleDisposeAliasChild();
                        return 0;
                    default:
                        Console.Error.WriteLine($"Unknown isolated test mode: {args[0]}");
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
    }
}
