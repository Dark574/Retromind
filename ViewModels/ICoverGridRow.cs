namespace Retromind.ViewModels;

internal interface ICoverGridRow
{
    int ColumnCount { get; }
    int ItemCount { get; }
    object GetItem(int column);
}
