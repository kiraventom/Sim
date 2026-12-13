namespace Sim.Model.Objects.Buildings;

/// <summary>
/// Шалаш — первое жилище жителя. Пока его нет, житель только и делает, что добывает ветки;
/// на постройку идёт <see cref="BRANCHES_REQUIRED"/> штук, и с этого дня у него есть дом
/// (в ядре шалаш — это <see cref="House"/>, поэтому сон, отдых и «свой угол» работают как
/// у настоящего дома, см. <see cref="Human.House"/>).
///
/// Отдельный класс, а не флаг у дома: размер, цвет и высота спрайта у шалаша свои,
/// а на карте он появляется не из генерации, а из работы жителя.
/// </summary>
internal sealed class Hut : House
{
    /// <summary>
    /// Размер шалаша: 4 × 4 м. Дом — 10 × 10, но шалаш из тридцати веток больше и не бывает;
    /// при этом внутрь он всё равно «вмещает» — житель там спит и отдыхает.
    /// </summary>
    public static new readonly double SIZE_CELLS = WorldSettings.Meters(4);

    /// <summary>Сколько веток нужно на шалаш.</summary>
    public const int BRANCHES_REQUIRED = 30;

    public Hut(int id, WorldSettings settings) : base(id, settings.CellsSize(SIZE_CELLS))
    {
    }
}
