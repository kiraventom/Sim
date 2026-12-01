using Sim.Geometry;

namespace Sim.Model;

/// <summary>
/// «Сколько тут идти»: во сколько раз медленнее и куда сносит.
///
/// Реализаций ровно две: ландшафт целиком (<see cref="TerrainGrid"/>) и каждое
/// препятствие по отдельности (у препятствия ответ дешёвый и не требует растеризации).
/// </summary>
internal interface ICostField
{
    /// <summary>Множитель скорости в точке (1 — обычная земля, 0 — пройти нельзя).</summary>
    double SpeedFactorAt(Point point);

    /// <summary>Снос за тик в точке, в долях карты (у стоячей воды и леса — нулевой).</summary>
    Point DriftAt(Point point);
}
