using Sim.Geometry;

namespace Sim.Model.Objects.Buildings;

internal class House : Building
{
    /// <summary>
    /// Размер дома: 10 × 10 м — обычный деревенский дом, это 100 клеток
    /// (<see cref="WorldSettings.CELL_METERS"/>). Именно в клетках, а не долей карты:
    /// на карте 2000×2000 он занимает 5% её ширины, на 15000×15000 — 0.7%.
    /// Крона взрослого дерева (60–100 клеток) бывает с этот дом — так и должно быть.
    /// </summary>
    public static readonly double SIZE_CELLS = WorldSettings.Meters(10);

    public Human Owner { get; private set; }

    public House(int id, WorldSettings settings) : base(id, settings.CellsSize(SIZE_CELLS))
    {
    }

    /// <summary>
    /// Дом своего размера: так ставится шалаш (<see cref="Hut"/>) — он тоже жилище,
    /// но из тридцати веток, и 10 × 10 м ему много.
    /// </summary>
    protected House(int id, Size size) : base(id, size)
    {
    }

    public bool AssignOwner(Human human, bool force = false)
    {
        if (IsSemaphoreSet())
            return true;

        using (_ = Semaphore())
        {
            if (Owner is not null)
            {
                if (!force)
                    return false;

                Owner.RemoveHouse();
            }

            Owner = human;
            return Owner.AssignHouse(this, force);
        }
    }

    public bool RemoveOwner()
    {
        if (IsSemaphoreSet())
            return true;

        using (_ = Semaphore())
        {
            if (Owner is null)
                return false;

            Owner.RemoveHouse();
            Owner = null;
            return true;
        }
    }
}

