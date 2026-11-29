using System.ComponentModel;

namespace SimUi;

/// <summary>
/// Строка списка жителей. Обновляется по месту (а не пересозданием списка),
/// чтобы не сбивать скролл и выделение каждые полсекунды.
/// </summary>
public class HumanRow : INotifyPropertyChanged
{
    public int Id { get; }

    private string _name = string.Empty;
    private string _position = string.Empty;

    public HumanRow(int id, string name)
    {
        Id = id;
        _name = name;
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
                return;

            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public string Position
    {
        get => _position;
        set
        {
            if (_position == value)
                return;

            _position = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Position)));
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;

    public override string ToString() => Name;
}
