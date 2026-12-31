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
    Auto = 1,
    DateTaken = 2,
    MonthTaken = 3,
    YearTaken = 4,
    TimeTaken = 5,
    FileSize = 6,
    ImageSize = 7,
    Orientation = 8,
    FileType = 9,
    MediaType = 10,
    Rating = 11,
    Flag = 12,
    Folder = 13,
    Tag = 14,
    People = 15,
    Geotag = 16,
    Camera = 17
}

public enum GalleryViewMode : byte
{
    Thumbnails = 0,
    ThumbnailsWithDateTaken = 1,
    ThumbnailsWithDateModified = 2,
    ThumbnailsWithFileSize = 3,
    ThumbnailsWithImageSize = 4,
    ThumbnailsWithRating = 5,
    ThumbnailsWithCaption = 6,
    ThumbnailsWithFileName = 7,
    Details = 8
}

public enum CacheVariant : byte
{
    GridThumb = 0,
    Preview = 1,
    VideoHoverSprite = 2
}

public enum MediaConvertFormat : byte
{
    Jpeg = 0,
    Png = 1,
    Webp = 2,
    Tiff = 3,
    Bmp = 4,
    Mp4H264 = 5,
    VideoFrameJpeg = 6
}
