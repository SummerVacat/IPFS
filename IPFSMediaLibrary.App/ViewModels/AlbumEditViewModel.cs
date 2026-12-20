using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace IPFSMediaLibrary.ViewModels;

/// <summary>编辑专辑分类、年份、标签与简介的对话框视图模型</summary>
public partial class AlbumEditViewModel : ObservableObject
{
    readonly AlbumEditRequest request;

    public string AlbumName => request.AlbumName;

    [ObservableProperty]
    private string category;

    [ObservableProperty]
    private string yearText;

    [ObservableProperty]
    private string description;

    [ObservableProperty]
    private string tagInput = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string errorText = "";

    [ObservableProperty]
    private bool hasTagSuggestions;

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    /// <summary>当前已添加的标签</summary>
    public ObservableCollection<string> Tags { get; } = [];

    /// <summary>尚未添加的已有标签，用于快速点击添加</summary>
    public ObservableCollection<string> TagSuggestions { get; } = [];

    public event Action<AlbumEditResult>? Saved;
    public event Action? Canceled;

    public AlbumEditViewModel(AlbumEditRequest request)
    {
        this.request = request;
        category = request.Category ?? string.Empty;
        yearText = request.Year?.ToString() ?? string.Empty;
        description = request.Description ?? string.Empty;
        foreach (var tag in request.Tags)
            AddTagCore(tag);
        UpdateSuggestions();
    }

    [RelayCommand]
    void AddTag()
    {
        ErrorText = "";
        if (!TryAddTagsFromInput()) return;
        UpdateSuggestions();
    }

    [RelayCommand]
    void AddSuggestedTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        ErrorText = "";
        if (AddTagCore(tag)) UpdateSuggestions();
    }

    [RelayCommand]
    void RemoveTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        var existing = Tags.FirstOrDefault(item =>
            string.Equals(item, tag, StringComparison.OrdinalIgnoreCase));
        if (existing != null) Tags.Remove(existing);
        UpdateSuggestions();
    }

    [RelayCommand]
    void Save()
    {
        ErrorText = "";
        if (!TryAddTagsFromInput()) return;

        int? year = null;
        if (!string.IsNullOrWhiteSpace(YearText))
        {
            if (!int.TryParse(YearText.Trim(), out var parsed) ||
                parsed < 1900 || parsed > DateTime.Now.Year + 1)
            {
                ErrorText = $"年份格式不正确，请输入 1900–{DateTime.Now.Year + 1} 之间的数字，或留空。";
                return;
            }
            year = parsed;
        }

        var text = Description.Trim();
        if (text.Length > AlbumMetadataService.MaxDescriptionLength)
        {
            ErrorText = $"简介不能超过 {AlbumMetadataService.MaxDescriptionLength} 个字符。";
            return;
        }

        Saved?.Invoke(new AlbumEditResult(
            Category.Trim(),
            year,
            text,
            Tags.Select(tag => tag.Trim()).Where(tag => tag.Length > 0).ToList()));
    }

    [RelayCommand]
    void Cancel() => Canceled?.Invoke();

    /// <summary>解析输入框中的标签（支持英文/中文逗号、分号分隔）</summary>
    bool TryAddTagsFromInput()
    {
        if (string.IsNullOrWhiteSpace(TagInput)) return true;
        var parts = TagInput.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries);
        var added = false;
        foreach (var part in parts)
        {
            var tag = part.Trim();
            if (tag.Length == 0) continue;
            if (tag.Length > AlbumMetadataService.MaxTagLength)
            {
                ErrorText = $"标签「{tag[..Math.Min(tag.Length, 12)]}…」超过 {AlbumMetadataService.MaxTagLength} 个字符。";
                return false;
            }
            added |= AddTagCore(tag);
        }
        if (added || !string.IsNullOrWhiteSpace(TagInput))
            TagInput = string.Empty;
        return true;
    }

    bool AddTagCore(string raw)
    {
        var tag = raw.Trim();
        if (tag.Length == 0) return false;
        if (tag.Length > AlbumMetadataService.MaxTagLength)
            tag = tag[..AlbumMetadataService.MaxTagLength];
        if (Tags.Any(item => string.Equals(item, tag, StringComparison.OrdinalIgnoreCase)))
            return false;
        Tags.Add(tag);
        return true;
    }

    void UpdateSuggestions()
    {
        TagSuggestions.Clear();
        foreach (var suggestion in request.TagSuggestions)
        {
            if (string.IsNullOrWhiteSpace(suggestion)) continue;
            if (Tags.Any(tag => string.Equals(tag, suggestion, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (TagSuggestions.Any(tag => string.Equals(tag, suggestion, StringComparison.OrdinalIgnoreCase)))
                continue;
            TagSuggestions.Add(suggestion);
        }
        HasTagSuggestions = TagSuggestions.Count > 0;
    }
}
