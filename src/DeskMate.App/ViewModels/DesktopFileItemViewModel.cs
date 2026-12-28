using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskMate.Core.Models;

namespace DeskMate.App.ViewModels;

/// <summary>
/// 桌面分类里的一个文件。只显示信息 + 提供「打开 / 在资源管理器中显示」，
/// 任何操作都不会移动或改名桌面上的文件。
/// </summary>
public sealed partial class DesktopFileItemViewModel : ObservableObject, IFocusable
{
    private readonly FolderManagerViewModel _owner;
    private readonly DesktopFile _file;

    /// <summary>构造条目。</summary>
    public DesktopFileItemViewModel(FolderManagerViewModel owner, DesktopFile file)
    {
        _owner = owner;
        _file = file;
        Path = file.Path;
    }

    /// <summary>完整路径（也用作去重键）。</summary>
    public string Path { get; }

    /// <summary>文件名，含扩展名。</summary>
    public string Name => _file.Name;

    /// <summary>卡片上的扩展名角标。没扩展名时用「文件」。</summary>
    public string Badge => _file.Extension.Length > 0 ? _file.Extension.ToUpperInvariant() : "文件";

    /// <summary>副标题：完整所在目录，一眼能看出是用户桌面还是公共桌面。</summary>
    public string Location => System.IO.Path.GetDirectoryName(_file.Path) ?? string.Empty;

    /// <summary>大小文本。</summary>
    public string SizeText => FileText.Size(_file.SizeBytes);

    /// <summary>修改时间文本。日期到「天」就够，时分在窄卡片上会被裁掉。</summary>
    public string ModifiedText => FileText.Modified(_file.ModifiedAt);

    /// <summary>是否被选中。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>键盘焦点在这条上。</summary>
    [ObservableProperty]
    private bool _isFocused;

    /// <summary>Windows 里这一类的默认图标（Word / PDF / Markdown…）；没取回来前界面画扩展名角标占位。</summary>
    [ObservableProperty]
    private BitmapSource? _icon;

    /// <summary>取类型图标。建卡时排上；图标服务按扩展名缓存，同类型只问一次 Shell。</summary>
    public async Task LoadIconAsync(int size)
    {
        try
        {
            Icon = await _owner.TypeIconAsync(Path, isDirectory: false, size);
        }
        catch (Exception)
        {
            // 取不到就留角标占位，和启动台「图标没取到画字母」同一口径。
        }
    }

    string IFocusable.FocusPath => Path;

    bool IFocusable.FocusIsDirectory => false;

    string IFocusable.FocusName => Name;

    /// <summary>是否已收藏。桌面文件与搜索结果里的文件卡片都能直接收藏，不必先变成受管文件夹。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StarGlyph))]
    [NotifyPropertyChangedFor(nameof(StarTip))]
    private bool _isFavorite;

    /// <summary>右下角星星的字形：实心=已收藏，描边=还没收藏。</summary>
    public string StarGlyph => IsFavorite ? "\uE735" : "\uE734";

    /// <summary>星星的悬停说明。</summary>
    public string StarTip => IsFavorite
        ? "已收藏 · 点一下从「★ 收藏」里移出"
        : "收藏到「★ 收藏」页 · 只记路径，不动文件";

    /// <summary>点星星：收藏 / 取消收藏这个文件。</summary>
    [RelayCommand]
    public Task ToggleFavoriteAsync() => _owner.ToggleFavoriteAsync(Path, Name);

    /// <summary>双击：用系统关联程序打开，和桌面上双击一致。</summary>
    [RelayCommand]
    public void Open() => _owner.OpenDesktopFile(this);

    /// <summary>右键：在资源管理器中选中该文件。</summary>
    [RelayCommand]
    public void Reveal() => _owner.RevealDesktopFile(this);

    /// <summary>右键「复制路径」。</summary>
    [RelayCommand]
    public void CopyPath() => _owner.CopyPath(this);

    /// <summary>右键「打开方式…」。</summary>
    [RelayCommand]
    public void OpenWith() => _owner.OpenWith(this);

    /// <summary>右键「重命名」：与浏览列表那一行同一条规则（只改名字、不挪位置、同名与非法字符拒绝）。</summary>
    [RelayCommand]
    public void Rename() => _owner.RequestEntryRename(new EntryTarget(Path, Name, false));

    /// <summary>右键「移到回收站」：窗口先二次确认，删除只进回收站。</summary>
    [RelayCommand]
    public void Recycle() => _owner.RequestEntryRecycle(new EntryTarget(Path, Name, false));

    /// <summary>右键「永久删除」：不进回收站、不可恢复，窗口会先把后果说清楚再动手。</summary>
    [RelayCommand]
    public void DeletePermanently() => _owner.RequestEntryPermanentDelete(new EntryTarget(Path, Name, false));
}
