namespace NasAmp.UI;

public readonly record struct MenuPage(
    int Start,
    int End,
    int Number,
    int Count)
{
    public static MenuPage Create(int itemCount, int selectedIndex, int pageSize)
    {
        if (itemCount < 0)
            throw new ArgumentOutOfRangeException(nameof(itemCount));
        if (pageSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        if (itemCount == 0)
            return new MenuPage(0, 0, 1, 1);
        if (selectedIndex < 0 || selectedIndex >= itemCount)
            throw new ArgumentOutOfRangeException(nameof(selectedIndex));

        var start = selectedIndex / pageSize * pageSize;
        var count = (itemCount + pageSize - 1) / pageSize;
        return new MenuPage(
            start,
            Math.Min(start + pageSize, itemCount),
            start / pageSize + 1,
            count);
    }

    public static int RecommendSize(int terminalHeight, int reservedLines = 10) =>
        Math.Max(3, Math.Min(15, terminalHeight - reservedLines));
}
