namespace Python.EmbeddingTest
{
    using System;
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
}
