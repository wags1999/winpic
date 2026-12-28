namespace WinPic.Core.Models;

public enum MediaType : byte
{
    Photo = 0,
    Video = 1,
    RawPhoto = 2,
    AnimatedImage = 3
}

public enum MediaFlag : sbyte
{
    Reject = -1,
    None = 0,
    Pick = 1
}

public enum MediaSortField : byte
{
    DateTaken = 0,
    DateModified = 1,
    FileName = 2,
    FileSize = 3,
    Rating = 4,
    Dimensions = 5
}

public enum SortDirection : byte
{
    Descending = 0,
    Ascending = 1
}

public enum MediaGroupBy : byte
{
    None = 0,
    Month = 1,
    Day = 2,
    Folder = 3,
    Rating = 4,
    MediaType = 5
}

public enum CacheVariant : byte
{
    GridThumb = 0,
    Preview = 1,
    VideoHoverSprite = 2
}
