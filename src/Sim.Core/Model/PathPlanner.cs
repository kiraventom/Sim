using System;
using System.Collections.Concurrent;
using System.Diagnostics;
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

    /// <summary>
    /// Готовый маршрут вместе с целью, под которую его просили.
    ///
    /// Сверять ответ с задачей по геометрии маршрута нельзя: если цель внутри дома
    /// (житель идёт домой, цель — центр дома), маршрут честно кончается у ближайшей
    /// проходимой клетки, и его конец с целью не совпадает. Раньше такой ответ
    /// выбрасывался как «чужой», житель просил маршрут заново — и стоял у дома навсегда.
    /// Поэтому цель возвращается эхом, как её и просили.
    /// </summary>
    internal readonly record struct Result(PathProfile Profile, Point Requested);

    /// <summary>
    /// Сколько времени отводим одному поиску в этом потоке.
    ///
    /// В тике столько нельзя (16.7 мс на всё), а здесь можно: поток никого не задерживает.
    /// Много давать тоже нельзя: пока один поиск идёт, остальные девятнадцать жителей ждут
    /// без маршрута. Сорок миллисекунд — это «обход через полкарты успевает», и при этом
    /// вся очередь разбирается меньше чем за секунду. Оборванный поиск больше не пропадает:
    /// он отдаёт частичный маршрут (см. <see cref="PathFinder"/>), житель идёт по нему
    /// и просит следующий уже с новой точки.
    /// </summary>
    private const double SearchBudgetMilliseconds = 40;

    private readonly PathProfiler _profiler;
    private readonly PathFinder _finder;
    private readonly ConcurrentQueue<Request> _queue = new();

    /// <summary>Готовые маршруты: забирает поток мира на ближайшем тике.</summary>
    private readonly ConcurrentDictionary<int, Result> _results = new();

    /// <summary>Запросы «в работе»: одному жителю не нужен второй поиск, пока не пришёл первый.</summary>
    private readonly ConcurrentDictionary<int, byte> _inFlight = new();

    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Thread _thread;

    // --- счётчики работы потока поиска (см. TakeRates) -----------------------
    private long _requested;
    private long _enqueued;
    private long _searches;
    private long _searchMicroseconds;
    private long _ratesStamp = Stopwatch.GetTimestamp();

    public PathPlanner(PathProfiler profiler, PathFinder finder)
    {
        _profiler = profiler;
        _finder = finder;

        // предел поиска поднимаем здесь, в конструкторе: PathFinder общий, и до старта
        // потока в нём стоит предел тика
        _finder.SearchBudgetMilliseconds = SearchBudgetMilliseconds;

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
    /// Строятся ли маршруты вообще.
    ///
    /// На высоком темпе мира прогулка длится секунды мира, а тик — уже секунды сам по себе:
    /// маршрут устаревает быстрее, чем строится, а заявки при этом растут вместе со скоростью
    /// мира (замерено на ×256: 8–9 тыс. заявок/с при 33 поисках/с и загрузке 63 %). Поэтому
    /// выше порога жители идут прямым/боковым шагом — это и есть тот же A*, только на один шаг.
    /// </summary>
    public volatile bool Enabled = true;

    /// <summary>
    /// Работа потока поиска за время с прошлого вызова: заявки, поиски, их суммарное время
    /// и загрузка (сколько процентов одного ядра съел поиск).
    ///
    /// Зачем: на высоких темпах мира спрос на маршруты растёт вместе со скоростью
    /// (каждая прогулка в мире требует нового маршрута), а поток поиска один. Без этих
    /// чисел с устройства не понять, что мир упирается не в тик, а в планирование.
    /// Зовёт только поток мира, раз в секунду (см. <see cref="Sim.Host.WorldHost"/>).
    /// </summary>
    public Rates TakeRates()
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = Math.Max(0.001, (now - _ratesStamp) / (double)Stopwatch.Frequency);
        _ratesStamp = now;

        var requested = Interlocked.Exchange(ref _requested, 0);
        var enqueued = Interlocked.Exchange(ref _enqueued, 0);
        var searches = Interlocked.Exchange(ref _searches, 0);
        var microseconds = Interlocked.Exchange(ref _searchMicroseconds, 0);

        // 1 с = 1 000 000 мкс — это 100 % одного ядра, отсюда деление на 10 000
        return new Rates(
            requested / seconds,
            enqueued / seconds,
            searches / seconds,
            microseconds / seconds / 10_000.0,
            _inFlight.Count,
            _queue.Count,
            searches > 0 ? microseconds / (double)searches / 1000.0 : 0);
    }

    /// <summary>Сколько работы сделал поток поиска за секунду (см. <see cref="TakeRates"/>).</summary>
    public readonly record struct Rates(
        double RequestsPerSecond,
        double EnqueuedPerSecond,
        double SearchesPerSecond,
        double LoadPercent,
        int InFlight,
        int Queued,
        double AverageSearchMilliseconds);

    /// <summary>
    /// Попросить маршрут. Возвращает false, если для этого жителя поиск уже идёт —
    /// тогда второй запрос не нужен.
    /// </summary>
    public bool TryRequest(int objectId, Point from, Point to, double speed)
    {
        if (!Enabled)
            return false;

        if (from.IsInvalid() || to.IsInvalid())
            return false;

        Interlocked.Increment(ref _requested);

        if (!_inFlight.TryAdd(objectId, 0))
            return false;

        Interlocked.Increment(ref _enqueued);

        _queue.Enqueue(new Request(objectId, from, to, speed));
        _signal.Release();

        return true;
    }

    /// <summary>Забрать готовый маршрут. Не блокирует: нет результата — нет.</summary>
    public bool TryTake(int objectId, out Result result) => _results.TryRemove(objectId, out result);

    /// <summary>
    /// Дождаться, пока поток поиска разберёт очередь.
    ///
    /// Нужно тестам и замерам: они зовут <see cref="Model.PathFinder"/> напрямую, а буферы
    /// поиска у него общие с потоком — одновременный поиск портит кучу A* (вплоть до
    /// OutOfMemory внутри поиска).
    /// </summary>
    public bool WaitIdle(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            if (_inFlight.IsEmpty && _queue.IsEmpty)
                return true;

            Thread.Sleep(5);
        }

        return false;
    }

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
                    var searchStarted = Stopwatch.GetTimestamp();
                    profile = _profiler.Plan(request.From, request.To, request.Speed);

                    // цена поиска — для панели и разбора скорости (см. TakeRates)
                    Interlocked.Add(ref _searchMicroseconds,
                        (Stopwatch.GetTimestamp() - searchStarted) * 1_000_000 / Stopwatch.Frequency);
                    Interlocked.Increment(ref _searches);
                }
                catch (Exception)
                {
                    // упавший поиск не должен ронять поток мира и не должен выглядеть как
                    // «цель недостижима»: житель пойдёт прямым шагом и попросит маршрут ещё раз
                    profile = PathProfile.Pending;
                }

                _inFlight.TryRemove(request.ObjectId, out _);

                // Отдаём всё, включая Pending («не успели в бюджет»): по нему житель
                // выждет паузу и попросит снова, а не будет просить каждый тик, забивая
                // очередь поиска одной и той же недостроенной работой
                _results[request.ObjectId] = new Result(profile, request.To);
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
