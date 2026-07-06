#nullable enable
using System;
using System.Collections.Concurrent;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;

namespace CarsonCore
{
    // Stage 14 (ported from old Carson): marshals document/database work onto AutoCAD's main
    // thread.
    //
    // The LLM streaming loop runs on background threads. Touching the drawing database from
    // there races with the UI thread: if the user clicks (or AutoCAD redraws) while a tool is
    // writing, AutoCAD aborts with a fatal eWasOpenForRead / scando.cpp assertion. AutoCAD
    // requires document/DB access on the main thread. Invoke() queues the work and runs it on
    // the next Application.Idle (main thread), blocking the calling background thread until it
    // finishes — so DB access stays serialized onto the one thread AutoCAD allows.
    //
    // When already on the main thread (a command-context call), the work runs inline.
    internal static class MainThread
    {
        private abstract class Job
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public Exception? Error;
            public abstract void Run();
        }

        private sealed class Job<T> : Job
        {
            public Func<T> Work = default!;
            public T Result = default!;
            public override void Run() => Result = Work();
        }

        private static readonly ConcurrentQueue<Job> Queue = new ConcurrentQueue<Job>();
        private static readonly object HookLock = new object();
        private static bool idleHooked;
        private static int mainThreadId = -1;

        // Called once from CarsonApp.Initialize (which AutoCAD runs on the main thread at NETLOAD).
        public static void Capture() => mainThreadId = Thread.CurrentThread.ManagedThreadId;

        public static bool OnMainThread =>
            mainThreadId < 0 || Thread.CurrentThread.ManagedThreadId == mainThreadId;

        public static T Invoke<T>(Func<T> work)
        {
            if (OnMainThread)
                return work();

            var job = new Job<T> { Work = work };
            Queue.Enqueue(job);
            EnsureHook();

            // Generous ceiling: while the user holds the mouse / a modal is up, Idle is delayed;
            // the job still runs as soon as the app goes idle. The timeout only guards a wedged
            // host.
            if (!job.Done.Wait(TimeSpan.FromSeconds(120)))
                throw new TimeoutException("MainThread.Invoke timed out waiting for the AutoCAD main thread.");

            if (job.Error != null)
                throw new Exception("main-thread work failed: " + job.Error.Message, job.Error);

            return job.Result;
        }

        public static void Invoke(Action work) => Invoke<object?>(() => { work(); return null; });

        private static void EnsureHook()
        {
            if (idleHooked)
                return;

            lock (HookLock)
            {
                if (idleHooked)
                    return;
                Application.Idle += OnIdle;
                idleHooked = true;
            }
        }

        // Runs on the main thread. Drains every queued job; callers submit one at a time and
        // block, so this normally runs a single job per fire.
        private static void OnIdle(object? sender, EventArgs e)
        {
            while (Queue.TryDequeue(out Job? job))
            {
                try { job.Run(); }
                catch (Exception ex) { job.Error = ex; }
                finally { job.Done.Set(); }
            }
        }
    }
}
