namespace StorageCleaner.Core.Scanning;

/// <summary>Broad content categories used for colouring and filtering across the app.</summary>
public enum FileCategory
{
    Folder,
    Video,
    Image,
    Audio,
    Archive,
    Document,
    Code,
    Program,
    SystemTemp,
    Other,
}

public static class FileCategories
{
    public static readonly IReadOnlyList<FileCategory> All = Enum.GetValues<FileCategory>();

    private static readonly Dictionary<string, FileCategory> ByExtension = Build();

    public static FileCategory Of(FsNode node) =>
        node.IsDirectory ? FileCategory.Folder : OfExtension(Path.GetExtension(node.Name));

    public static FileCategory OfExtension(string extension) =>
        extension.Length > 1 && ByExtension.TryGetValue(extension, out var c) ? c : FileCategory.Other;

    public static string DisplayName(FileCategory c) => c switch
    {
        FileCategory.Folder => "Folders",
        FileCategory.Video => "Video",
        FileCategory.Image => "Images",
        FileCategory.Audio => "Audio",
        FileCategory.Archive => "Archives & disk images",
        FileCategory.Document => "Documents",
        FileCategory.Code => "Code & data",
        FileCategory.Program => "Programs & libraries",
        FileCategory.SystemTemp => "System, temp & logs",
        _ => "Other",
    };

    private static Dictionary<string, FileCategory> Build()
    {
        var d = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);
        void Add(FileCategory c, string list)
        {
            foreach (var e in list.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d["." + e] = c;
        }

        Add(FileCategory.Video, "mp4 mkv avi mov wmv flv webm m4v mpg mpeg m2ts mts ts vob 3gp ogv insv lrv braw r3d");
        Add(FileCategory.Image, "jpg jpeg png gif bmp tif tiff webp heic heif raw cr2 cr3 nef arw dng orf rw2 psd psb svg ico xcf kra exr hdr");
        Add(FileCategory.Audio, "mp3 wav flac aac ogg oga m4a wma opus aiff aif mid midi ape alac");
        Add(FileCategory.Archive, "zip rar 7z tar gz tgz bz2 xz zst cab iso img vhd vhdx vdi vmdk qcow2 wim esd dmg apk xapk appx appxbundle msixbundle nupkg jar whl");
        Add(FileCategory.Document, "pdf doc docx xls xlsx xlsm ppt pptx odt ods odp rtf txt md epub mobi one pst ost msg eml csv tex pages numbers key vsdx");
        Add(FileCategory.Code, "cs c cpp h hpp py js ts tsx jsx java kt go rs rb php swift m mm json xml yaml yml toml ini cfg sql db sqlite sqlite3 mdb accdb ldf mdf parquet h5 hdf5 npy npz pkl pt pth onnx safetensors ckpt gguf bin dat bag mcap ulg tlog log2 ipynb");
        Add(FileCategory.Program, "exe dll msi msix msp sys drv ocx cpl efi mui so dylib pdb lib a obj o node pyd");
        Add(FileCategory.SystemTemp, "tmp temp log etl evtx dmp mdmp cache bak old chk crdownload partial part swp lock");
        return d;
    }
}
