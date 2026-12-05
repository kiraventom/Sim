using System;
using System.Collections.Concurrent;
using System.Threading;
using Sim.Geometry;

namespace Sim.Model;

/// <summary>
/// Построение маршрутов в отдельном потоке.
///
/// Зачем: тик мира идёт 60 раз в секунду, а шаг жителя — фиксированное расстояние за тик.
/// Значит любой тик дороже 16.7 мс роняет скорость ВСЕХ жителей сразу. A* по сетке
/// местности на телефоне стоит десятки миллисекунд и в тик не влезает физически —
/// замерено с устройства: 40 тиков из 120 дольше периода, план каждый раз упирался
/// в бюджет и обрывался, мир шёл 51 тик/с вместо 60.
///
/// Поэтому поиск уехал в свой поток: тик только просит маршрут и берёт готовый,
/// а пока маршрута нет — житель идёт прямым/боковым шагом (это было и раньше).
/// Поток один: <see cref="PathFinder"/> держит общие буферы и не потокобезопасен,
/// да и двух параллельных поисков на телефоне не нужно.
/// </summary>
internal sealed class PathPlanner : IDisposable
{
    private readonly record struct Request(int ObjectId, Point From, Point To, double Speed);

    private readonly PathProfiler _profiler;
    private readonly ConcurrentQueue<Request> _queue = new();

    /// <summary>Готовые маршруты: забирает поток мира на ближайшем тике.</summary>
    private readonly ConcurrentDictionary<int, PathProfile> _results = new();

    /// <summary>Запросы «в работе»: одному жителю не нужен второй поиск, пока не пришёл первый.</summary>
    private readonly ConcurrentDictionary<int, byte> _inFlight = new();

    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Thread _thread;

    public PathPlanner(PathProfiler profiler)
    {
        _profiler = profiler;

        _thread = new Thread(Work)
        {
            IsBackground = true,
            Name = "sim-path-planner",
            // Приоритет ниже обычного — это не косметика. Поиск маршрута занимает
            // ядро десятками миллисекунд подряд, и на слабом устройстве он отбирал
            // процессор у тика мира: замерено на одном ядре — 52 тика/с вместо 60.
            // С пониженным приоритетом поиск доедает то, что осталось от тика и рендера.
            Priority = ThreadPriority.BelowNormal,
        };

        _thread.Start();
    }

    /// <summary>Сколько маршрутов сейчас ждёт готовности (для панели и тестов).</summary>
    public int PendingCount => _inFlight.Count;

    /// <summary>
    /// Попросить маршрут. Возвращает false, если для этого жителя поиск уже идёт —
    /// тогда второй запрос не нужен.
    /// </summary>
    public bool TryRequest(int objectId, Point from, Point to, double speed)
    {
        if (from.IsInvalid() || to.IsInvalid())
            return false;

        if (!_inFlight.TryAdd(objectId, 0))
            return false;

        _queue.Enqueue(new Request(objectId, from, to, speed));
        _signal.Release();

        return true;
    }

    /// <summary>Забрать готовый маршрут. Не блокирует: нет результата — нет.</summary>
    public bool TryTake(int objectId, out PathProfile profile) => _results.TryRemove(objectId, out profile);

    /// <summary>Забыть про жителя: старый результат (например, от прошлого мира) больше не нужен.</summary>
    public void Forget(int objectId)
    {
        _results.TryRemove(objectId, out _);
        _inFlight.TryRemove(objectId, out _);
    }

    private void Work()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            try
            {
                _signal.Wait(_cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            while (_queue.TryDequeue(out var request))
            {
                if (_cancellation.IsCancellationRequested)
                    return;

                PathProfile profile;

                try
                {
                    // бюджет тика здесь не нужен: этот поток никого не задерживает.
                    // Свои пределы (SearchBudgetMilliseconds на поиск) остаются, чтобы
                    // совсем плохой случай не занял его на секунды
                    _profiler.BeginUnlimitedTick();
                    profile = _profiler.Plan(request.From, request.To, request.Speed);
                }
                catch (Exception)
                {
                    // упавший поиск не должен ронять поток мира: житель просто пойдёт
                    // прямым шагом и попросит маршрут ещё раз
                    profile = PathProfile.None;
                }

                _inFlight.TryRemove(request.ObjectId, out _);

                // Pending здесь означает «не успели в свой же бюджет» — повторять сразу
                // бессмысленно, житель попросит снова, когда упрётся.
                // А «маршрута нет» (Failed) отдаём как есть: по нему житель бросит
                // недостижимую задачу, иначе он будет просить её вечно
                if (profile.Kind == PathProfileKind.Pending)
                    continue;

                _results[request.ObjectId] = profile;
            }
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _signal.Release();

        // поток фоновый: ждать его не обязательно, но дадим ему шанс выйти сам
        _thread.Join(TimeSpan.FromMilliseconds(200));

        _cancellation.Dispose();
        _signal.Dispose();
    }
}
