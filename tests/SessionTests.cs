using System.Collections.Concurrent;

namespace Bydev.Tests;

/// <summary>
/// 명세 2절(1.2.2) — 잠금을 보유한 채 포트를 부르지 않는다. C#의 lock은 같은 스레드가 다시 들어갈 수 있어 같은 스레드에서 읽는 State는 멈추지 않지만,
/// 로거 · 난수가 다른 스레드(UI 스레드 등)에서 State를 읽고 기다리면 멈췄다. 예전에는 Start가 NewUuid를, 지문 계산이 Warn · NewUuid를 세션 잠금 안에서
/// 불렀다.
/// </summary>
public class SessionTests
{
    /// <summary>부를 때마다 다른 스레드에서 세션 상태를 읽고 끝나기를 기다리는 로거 · 난수다.</summary>
    private sealed class StateReader : IBydevLogger, IRandom
    {
        private LicenseSession? _session;
        private int _warns;
        private int _uuids;

        public int Warns => Volatile.Read(ref _warns);

        public void Attach(LicenseSession session) => Volatile.Write(ref _session, session);

        private void ReadElsewhere()
        {
            var session = Volatile.Read(ref _session);
            if (session is null) return;
            var reader = new Thread(() => _ = session.State) { IsBackground = true };
            reader.Start();
            reader.Join();
        }

        public void Debug(string message) { }

        public void Info(string message) { }

        public void Warn(string message)
        {
            ReadElsewhere();
            Interlocked.Increment(ref _warns);
        }

        public double NextDouble()
        {
            ReadElsewhere();
            return 0.5;
        }

        public string NewUuid()
        {
            ReadElsewhere();
            return $"00000000-0000-4000-8000-{Interlocked.Increment(ref _uuids):D12}";
        }
    }

    /// <summary>기기 식별자를 주지 못한다 — SDK가 실행 동안만 쓰는 ID로 물러난다(명세 10절).</summary>
    private sealed class EmptyFingerprint : IFingerprintSource
    {
        public Task<string?> ReadAsync() => Task.FromResult<string?>(null);
    }

    /// <summary>예약을 받기만 하고 돌리지 않는다 — 시작한 획득이 네트워크로 나가지 않게.</summary>
    private sealed class IdleScheduler : IScheduler
    {
        public IDisposable Schedule(TimeSpan delay, Func<Task> task) => new Nothing();

        private sealed class Nothing : IDisposable
        {
            public void Dispose() { }
        }
    }

    private static (LicenseSession Session, StateReader Reader) StateReadingSession()
    {
        var reader = new StateReader();
        var client = new LicenseClient(new LicenseClientOptions
        {
            BaseUrl = "http://127.0.0.1:1",
            ClientId = "cli_01J9M0Y6X4N3Q8ZD5R2KT7VCPW",
            ProductId = "prod_01J9KZ3F7W2X8YQ4N6M5R1TBCD",
            Scopes = ["session.write"],
            Device = new DeviceInfo("TEST-PC", "WINDOWS"),
            Ports = new Ports
            {
                Store = new MemoryCredentialStore(),
                Scheduler = new IdleScheduler(),
                Random = reader,
                Fingerprint = new EmptyFingerprint(),
                Logger = reader,
            },
        });
        var session = client.Session;
        reader.Attach(session);
        return (session, reader);
    }

    /// <summary><paramref name="run"/>이 끝나기를 기다린다 — 멈추면(교착) 시험 실패다.</summary>
    private static void Within(string what, Action run)
    {
        var done = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            run();
            done.Set();
        })
        { IsBackground = true };
        worker.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)), $"{what}: 5초 안에 끝나지 않았다 — 잠금을 보유한 채 포트를 불렀다");
    }

    [Fact]
    public void PortsReadingStateDoNotDeadlock()
    {
        var (session, reader) = StateReadingSession();
        Within("Start", session.Start);
        Assert.IsType<SessionState.Starting>(session.State);
        Within("지문 계산(물러남)", () => session.FingerprintHashAsync().GetAwaiter().GetResult());
        Assert.Equal(1, reader.Warns);
    }

    [Fact]
    public void FallbackFingerprintAdoptedOnce()
    {
        var (session, reader) = StateReadingSession();
        var hashes = new ConcurrentBag<string>();
        Within("동시 지문 계산", () =>
        {
            using var gate = new ManualResetEventSlim();
            var workers = Enumerable.Range(0, 16)
                .Select(_ => new Thread(() =>
                {
                    gate.Wait();
                    hashes.Add(session.FingerprintHashAsync().GetAwaiter().GetResult());
                })
                { IsBackground = true })
                .ToList();
            workers.ForEach(w => w.Start());
            gate.Set();
            workers.ForEach(w => w.Join());
        });
        Assert.Equal(16, hashes.Count);
        Assert.Single(hashes.Distinct());
        Assert.Equal(1, reader.Warns);
    }
}
