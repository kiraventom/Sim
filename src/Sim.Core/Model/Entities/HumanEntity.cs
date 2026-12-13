using Sim.Geometry;
using Sim.Host;

namespace Sim.Model.Entities;

/// <summary>
/// Поза жителя на карте: от неё зависит и силуэт, и высота области тапа
/// (см. <c>SpritePainter.UpFactor</c>).
/// </summary>
public enum HumanPose
{
    /// <summary>Стоит или идёт.</summary>
    Standing,

    /// <summary>Сидит: дневной отдых (под кроной, дома или где пришлось).</summary>
    Sitting,

    /// <summary>Лежит на боку: ночной сон.</summary>
    Lying,
}

/// <summary>
/// Что житель делает — по этому рендер его и шевелит: шагает, трясёт дерево, пьёт.
/// В пути он всегда <see cref="Walking"/>, даже если идёт к постели или к воде.
/// </summary>
public enum HumanAction
{
    /// <summary>Стоит на месте (или его шаг упёрся в стену).</summary>
    Idle,

    /// <summary>Идёт: шаг с покачиванием.</summary>
    Walking,

    /// <summary>Трясёт дерево: раскачивается у ствола.</summary>
    Shaking,

    /// <summary>Пьёт воду: наклоняется вперёд.</summary>
    Drinking,
}

public readonly struct HumanEntity(int id, RectI rect, string name, HumanPose pose, HumanAction action) : IRectEntity
{
    public int ObjectId => id;
    public RectI Rect => rect;

    /// <summary>Имя жителя: и в списке, и в подписи на карте, и в панели деталей.</summary>
    public string Name => name;

    /// <summary>
    /// Стоит, сидит или лежит. Спит — лежит на боку (см. <c>SpritePainter.DrawHuman</c>),
    /// отдыхает — сидит; у обеих поз область тапа ниже, чем у стоящего.
    /// </summary>
    public HumanPose Pose => pose;

    /// <summary>Что делает: по этому рендер выбирает анимацию (шаг, тряска, питьё).</summary>
    public HumanAction Action => action;

    /// <summary>
    /// Спит — значит лежит. Отдых больше не лежачий: он сидячий (см. <see cref="Pose"/>),
    /// поэтому проверять «лежит» через этот признак могут только сон и старые тесты.
    /// </summary>
    public bool IsLying => pose == HumanPose.Lying;
}
