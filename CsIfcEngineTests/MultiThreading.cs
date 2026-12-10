using RDF;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CsIfcEngineTests 
{
    /// <summary>
    /// Checks the thread-compatibility contract of ifcEngine at SdaiModel level:
    ///  - calls on different SdaiModel handles may run concurrently from different threads;
    ///  - calls on the same SdaiModel must be serialized by the caller (external lock per model).
    /// Every scenario is run by dedicated threads, thread pool work items and tasks.
    /// The test waits for all workers and fails if any of them failed or did not finish in time.
    /// </summary>
    class MultiThreading : CsTests.TestBase
    {
        class ThreadInfo
        {
            public string type;
            public int num;
            public ThreadInfo(string type, int num) { this.type = type; this.num = num; }
            public override string ToString() { return (type ?? "main thread") + " #" + num; }
        }

        const int N = 10; //workers of each kind (thread, pool item, task) in a scenario
        const int WorkersTimeoutMs = 120 * 1000; //a worker blocked in the engine must fail the test, not hang it

        public static void Test()
        {
            DistinctModelPerThread();
            SharedModelWithLock(1);
            SharedModelWithLock(3);
            OpenCloseWhileOthersInUse();
        }

        //each worker opens, uses and closes its own model, no synchronization is required
        static void DistinctModelPerThread()
        {
            ENTER_TEST();

            RunWorkers(N, true, (ti) =>
            {
                //open null-model test
                var model = IFCEngine.sdaiOpenModelBN(0, "NotExist", "IFC4");
                ASSERT(model == 0);

                model = OpenTestModel();

                ReadUnits(model, 3);
                ModifyPropertySet(model);

                IFCEngine.sdaiCloseModel(model);
            });
        }

        //several workers share the same model(s), each model is protected by its own lock
        //with modelCount > 1 the workers use different models concurrently and the same model sequentially
        static void SharedModelWithLock(int modelCount)
        {
            ENTER_TEST(modelCount.ToString() + " model(s)");

            const int iterations = 5;

            var models = new long[modelCount];
            var locks = new object[modelCount];
            var writes = new int[modelCount];
            var lastName = new string[modelCount];
            var expectedWrites = new int[modelCount];

            for (int m = 0; m < modelCount; m++)
            {
                models[m] = OpenTestModel();
                locks[m] = new object();
            }

            //all workers plus single-threaded pass
            for (int num = 0; num < N; num++)
                expectedWrites[num % modelCount] += 3 * iterations;
            expectedWrites[0] += iterations;

            RunWorkers(N, false, (ti) =>
            {
                int m = ti.num % modelCount;

                for (int i = 0; i < iterations; i++)
                {
                    lock (locks[m])
                    {
                        long model = models[m];

                        ReadUnits(model, 1);

                        IFC4x3.IfcPropertySet pset = IFCEngine.internalGetInstanceFromP21Line(model, 84);
                        ASSERT(pset != 0);

                        //the written value must not be changed by other threads while the lock is held
                        string name = string.Format("{0}-{1}", ti, i);
                        pset.Name = name;
                        Thread.Yield();
                        ASSERT((string)pset.Name == name);
                        lastName[m] = name;
                        writes[m]++;

                        //temporary remove a property, the set must be consistent
                        var props = pset.HasProperties;
                        ASSERT(props.Count == 7);
                        var first = props[0];
                        props.RemoveAt(0);
                        pset.put_HasProperties(props);
                        Thread.Yield();
                        ASSERT(pset.HasProperties.Count == 6);

                        props = pset.HasProperties;
                        props.Add(first);
                        pset.put_HasProperties(props);
                        ASSERT(pset.HasProperties.Count == 7);
                    }
                }
            });

            for (int m = 0; m < modelCount; m++)
            {
                //no lost updates and the model is intact
                ASSERT(writes[m] == expectedWrites[m]);

                IFC4x3.IfcPropertySet pset = IFCEngine.internalGetInstanceFromP21Line(models[m], 84);
                ASSERT((string)pset.Name == lastName[m]);
                ASSERT(pset.HasProperties.Count == 7);
                ReadUnits(models[m], 1);

                IFCEngine.sdaiCloseModel(models[m]);
            }
        }

        //some workers keep using their models while other workers open and close models
        static void OpenCloseWhileOthersInUse()
        {
            ENTER_TEST();

            const int userRounds = 40;
            const int churnCycles = 20;

            RunWorkers(N, false, (ti) =>
            {
                if (ti.num % 2 == 0)
                {
                    //long living model
                    var model = OpenTestModel();
                    for (int i = 0; i < userRounds; i++)
                    {
                        ReadUnits(model, 1);
                        Thread.Yield();
                    }
                    IFCEngine.sdaiCloseModel(model);
                }
                else
                {
                    //short living models
                    for (int i = 0; i < churnCycles; i++)
                    {
                        var model = OpenTestModel();
                        ReadUnits(model, 1);
                        IFCEngine.sdaiCloseModel(model);

                        var created = IFCEngine.sdaiCreateModelBN(0, "IFC4x3");
                        ASSERT(created != 0);
                        IFC4x3.IfcPropertySet pset = IFC4x3.IfcPropertySet.Create(created);
                        pset.Name = ti.ToString();
                        ASSERT((string)pset.Name == ti.ToString());
                        IFCEngine.sdaiCloseModel(created);
                    }
                }
            });
        }

        static long OpenTestModel()
        {
            string basePath = AppContext.BaseDirectory;
            string fullPath = Path.GetFullPath(Path.Combine(basePath, "..\\TestData\\ModelCheckerIFC4x3.ifc"));

            var model = IFCEngine.sdaiOpenModelBN(0, fullPath, "IFC4x3");
            ASSERT(model != 0);
            return model;
        }

        static void ReadUnits(long model, int repeat)
        {
            for (int i = 0; i < repeat; i++)
            {
                IFC4x3.IfcUnitAssignment unitsAssmt = RDF.IFCEngine.internalGetInstanceFromP21Line(model, 9);
                ASSERT(unitsAssmt != 0);

                var units = unitsAssmt.Units;
                ASSERT(units.Count == 6);
                int cntNamed = 0;
                foreach (var unit in units)
                {
                    var named = unit.IfcNamedUnit;
                    if (named != 0)
                    {
                        var a = named.UnitType; 
                        cntNamed++;
                    }
                }
                ASSERT(cntNamed == 6);
            }
        }

        //expects a model just opened from the test file
        static void ModifyPropertySet(long model)
        {
            for (int i = 0; i < 3; i++)
            {
                IFC4x3.IfcPropertySet pset = RDF.IFCEngine.internalGetInstanceFromP21Line(model, 84);
                ASSERT(pset != 0);

                pset.Name = ("NewName");

                var props = pset.HasProperties;
                ASSERT(props.Count == 7 - i);
                props.RemoveAt(0);
                pset.put_HasProperties(props);
            }
        }

        /// <summary>
        /// Runs the worker N times in dedicated threads, in thread pool and in tasks, and waits for all of them.
        /// The worker is also run once in the calling thread to check that all assertions are correct.
        /// Throws if any worker failed or if the workers did not finish in time.
        /// </summary>
        static void RunWorkers(int count, bool staggerStart, Action<ThreadInfo> worker)
        {
            worker(new ThreadInfo(null, 0));

            var errors = new ConcurrentQueue<string>();
            var threads = new List<Thread>();

            //not disposed: workers that are late after timeout still can signal it
            var finished = new CountdownEvent(3 * count);

            Action<object> proc = (object oti) =>
            {
                var ti = (ThreadInfo)oti;
                try
                {
                    if (staggerStart)
                        Thread.Sleep(10 * (10 - ti.num % 10));

                    worker(ti);
                }
                catch (Exception e)
                {
                    errors.Enqueue(string.Format("{0}: {1}", ti, e));
                }
                finally
                {
                    finished.Signal();
                }
            };

            for (int i = 0; i < count; i++)
            {
                //test working thread
                var th = new Thread(new ParameterizedThreadStart(proc));
                th.IsBackground = true;
                threads.Add(th);
                th.Start(new ThreadInfo("working thread", i));

                //test thread pool
                ThreadPool.QueueUserWorkItem(new WaitCallback(proc), new ThreadInfo("pulled thread", i));

                //test task
                Task.Factory.StartNew(proc, new ThreadInfo("task", i));
            }

            bool allFinished = finished.Wait(WorkersTimeoutMs);

            if (!errors.IsEmpty)
            {
                throw new ApplicationException(string.Format("{0} multi-thread worker(s) failed:{1}{2}", errors.Count, Environment.NewLine, string.Join(Environment.NewLine, errors)));
            }

            if (!allFinished)
            {
                throw new ApplicationException(string.Format("multi-thread workers did not finish in {0} ms, {1} still running", WorkersTimeoutMs, finished.CurrentCount));
            }

            foreach (var th in threads)
                th.Join();
        }
    }
}
