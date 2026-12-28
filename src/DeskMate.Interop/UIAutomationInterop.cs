using System.Runtime.InteropServices;

namespace DeskMate.Interop;

/// <summary>
/// UIAutomation 客户端 COM 接口的手写互操作。
/// <para>
/// 托盘图标在 Win11 上是 XAML 岛里的东西，没有各自的 HWND，也没有 ToolbarWindow32 可问，
/// 从外部「点一下某个托盘图标」只有 UIA 一条路：按 AutomationId/Name 找到按钮元素，
/// 拿它的 BoundingRectangle，再用 SendInput 在那个位置合成鼠标点击。
/// </para>
/// <para>
/// 接口声明<b>只覆盖 vtable 的前缀</b>（本文件只用得到 ElementFromHandle / CreatePropertyCondition
/// 之前那一段），槽位对齐靠「按 SDK 的 UIAutomationClient.idl 声明顺序逐个排列」，签名取自
/// 10.0.26100 的官方 idl，没用到的方法也如实占位 —— 顺序错一位就是崩溃，不省这几行。
/// </para>
/// </summary>
public static class UIAutomationInterop
{
    /// <summary>托盘图标这类「窗口里的一个按钮」的控件类型。</summary>
    public const int ButtonControlTypeId = 50000;

    /// <summary>元素 Name（托盘按钮上是气泡提示文字，微信就是「微信」）。</summary>
    public const int NamePropertyId = 30005;

    /// <summary>元素 ControlType。</summary>
    public const int ControlTypePropertyId = 30003;

    /// <summary>UIA 进程 Id 属性。</summary>
    public const int ProcessIdPropertyId = 30002;

    /// <summary>InvokePattern Id，用于无鼠标位移地直接触发任务栏溢出箭头等 UIA 按钮。</summary>
    public const int InvokePatternId = 10000;

    /// <summary>TreeScope：整个子树（含子窗口与更深一层）。</summary>
    public const int TreeScopeDescendants = 0x4;

    private const string ClsidCuiAutomation = "ff48dba4-60ef-4201-aa87-54103eef594e";

    /// <summary>创建 UIA 客户端对象。失败（极老的系统）返回 null，调用方兜底。</summary>
    public static IUIAutomation? TryCreateAutomation()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid(ClsidCuiAutomation));
            return type is null ? null : Activator.CreateInstance(type) as IUIAutomation;
        }
        catch (Exception)
        {
            // COM 激活失败（文件损坏、权限）：托盘唤回不可用，不影响其余功能。
            return null;
        }
    }

    /// <summary>把 BSTR 出参读成托管字符串，读完即释放。句柄为零返回空串。</summary>
    public static string ReadString(IntPtr bstr)
        => bstr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringBSTR(bstr) ?? string.Empty;

    /// <summary>释放 BSTR 出参。与 <see cref="ReadString"/> 配套，调用方负责两者只做一次。</summary>
    public static void FreeString(IntPtr bstr)
    {
        if (bstr != IntPtr.Zero)
        {
            Marshal.FreeBSTR(bstr);
        }
    }
}

/// <summary>条件对象。对客户端只是个不透明的筛选器，由 <see cref="IUIAutomation"/> 造出来传进去。</summary>
[ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationCondition
{
}

/// <summary>UIA InvokePattern，直接触发按钮的默认点击动作而不移动鼠标。</summary>
[ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationInvokePattern
{
    /// <summary>触发元素。</summary>
    [PreserveSig] int Invoke();
}

/// <summary>元素集合（FindAll 的返回）。只用到 Length 和按下标取。</summary>
[ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationElementArray
{
    /// <summary>集合长度。</summary>
    [PreserveSig] int Length(out int length);

    /// <summary>按下标取元素。</summary>
    [PreserveSig] int GetElement(int index, out IUIAutomationElement element);
}

/// <summary>UIA 元素。声明到 <c>CurrentBoundingRectangle</c>（第 41 个槽）为止 —— 后面的用不到。</summary>
[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationElement
{
    /// <summary>把元素设为焦点。</summary>
    [PreserveSig] int SetFocus();

    /// <summary>取 RuntimeId。占位。</summary>
    [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);

    /// <summary>在 <paramref name="scope"/> 范围里按条件找第一个。</summary>
    [PreserveSig] int FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);

    /// <summary>在 <paramref name="scope"/> 范围里按条件找全部。</summary>
    [PreserveSig] int FindAll(int scope, IUIAutomationCondition condition, out IUIAutomationElementArray found);

    /// <summary>FindFirst 带缓存版本。占位。</summary>
    [PreserveSig] int FindFirstBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest, out IUIAutomationElement found);

    /// <summary>FindAll 带缓存版本。占位。</summary>
    [PreserveSig] int FindAllBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest, out IUIAutomationElementArray found);

    /// <summary>按缓存请求重建元素。占位。</summary>
    [PreserveSig] int BuildUpdatedCache(IntPtr cacheRequest, out IUIAutomationElement updatedElement);

    /// <summary>取当前属性值（VARIANT）。占位。</summary>
    [PreserveSig] int GetCurrentPropertyValue(int propertyId, out object retVal);

    /// <summary>取当前属性值（VARIANT，可忽略默认值）。占位。</summary>
    [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, out object retVal);

    /// <summary>取缓存属性值（VARIANT）。占位。</summary>
    [PreserveSig] int GetCachedPropertyValue(int propertyId, out object retVal);

    /// <summary>取缓存属性值（VARIANT，可忽略默认值）。占位。</summary>
    [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, out object retVal);

    /// <summary>取当前模式（按 iid）。占位。</summary>
    [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);

    /// <summary>取缓存模式（按 iid）。占位。</summary>
    [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);

    /// <summary>取当前模式（IUnknown）。占位。</summary>
    [PreserveSig] int GetCurrentPattern(int patternId, out IntPtr patternObject);

    /// <summary>取缓存模式（IUnknown）。占位。</summary>
    [PreserveSig] int GetCachedPattern(int patternId, out IntPtr patternObject);

    /// <summary>取缓存父元素。占位。</summary>
    [PreserveSig] int GetCachedParent(out IUIAutomationElement parent);

    /// <summary>取缓存子元素。占位。</summary>
    [PreserveSig] int GetCachedChildren(out IUIAutomationElementArray children);

    /// <summary>元素所属进程 Id。XAML 宿主里它给的是宿主（explorer）的，不是托盘图标主人的。</summary>
    [PreserveSig] int CurrentProcessId(out int retVal);

    /// <summary>控件类型 Id（50000 = Button）。</summary>
    [PreserveSig] int CurrentControlType(out int retVal);

    /// <summary>本地化控件类型名。占位。</summary>
    [PreserveSig] int CurrentLocalizedControlType(out IntPtr retVal);

    /// <summary>Name：托盘按钮上是气泡提示文字（微信的托盘提示就是「微信」）。</summary>
    [PreserveSig] int CurrentName(out IntPtr retVal);

    /// <summary>加速键。占位。</summary>
    [PreserveSig] int CurrentAcceleratorKey(out IntPtr retVal);

    /// <summary>访问键。占位。</summary>
    [PreserveSig] int CurrentAccessKey(out IntPtr retVal);

    /// <summary>是否有键盘焦点。占位。</summary>
    [PreserveSig] int CurrentHasKeyboardFocus(out int retVal);

    /// <summary>是否可获得键盘焦点。占位。</summary>
    [PreserveSig] int CurrentIsKeyboardFocusable(out int retVal);

    /// <summary>是否启用。占位。</summary>
    [PreserveSig] int CurrentIsEnabled(out int retVal);

    /// <summary>AutomationId。占位。</summary>
    [PreserveSig] int CurrentAutomationId(out IntPtr retVal);

    /// <summary>类名。占位。</summary>
    [PreserveSig] int CurrentClassName(out IntPtr retVal);

    /// <summary>帮助文字。占位。</summary>
    [PreserveSig] int CurrentHelpText(out IntPtr retVal);

    /// <summary>文化。占位。</summary>
    [PreserveSig] int CurrentCulture(out int retVal);

    /// <summary>是否 ControlElement。占位。</summary>
    [PreserveSig] int CurrentIsControlElement(out int retVal);

    /// <summary>是否 ContentElement。占位。</summary>
    [PreserveSig] int CurrentIsContentElement(out int retVal);

    /// <summary>是否密码框。占位。</summary>
    [PreserveSig] int CurrentIsPassword(out int retVal);

    /// <summary>对应的原生窗口句柄（有 HWND 的元素才有值）。</summary>
    [PreserveSig] int CurrentNativeWindowHandle(out IntPtr retVal);

    /// <summary>ItemType。占位。</summary>
    [PreserveSig] int CurrentItemType(out IntPtr retVal);

    /// <summary>是否在屏幕外。占位。</summary>
    [PreserveSig] int CurrentIsOffscreen(out int retVal);

    /// <summary>方向。占位。</summary>
    [PreserveSig] int CurrentOrientation(out int retVal);

    /// <summary>FrameworkId。占位。</summary>
    [PreserveSig] int CurrentFrameworkId(out IntPtr retVal);

    /// <summary>IsRequiredForForm。占位。</summary>
    [PreserveSig] int CurrentIsRequiredForForm(out int retVal);

    /// <summary>ItemStatus。占位。</summary>
    [PreserveSig] int CurrentItemStatus(out IntPtr retVal);

    /// <summary>屏幕矩形（物理像素）。点击坐标就从这里算。</summary>
    [PreserveSig] int CurrentBoundingRectangle(out WindowInterop.WinRect retVal);
}

/// <summary>UIA 客户端主对象。声明到 <c>CreatePropertyCondition</c>（第 21 个槽）为止。</summary>
[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomation
{
    /// <summary>比较两个元素。占位。</summary>
    [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);

    /// <summary>比较 RuntimeId。占位。</summary>
    [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);

    /// <summary>取桌面根元素。占位。</summary>
    [PreserveSig] int GetRootElement(out IUIAutomationElement root);

    /// <summary>由 HWND 取元素 —— 任务栏窗口就是从这里进 UIA 树的。</summary>
    [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);

    /// <summary>由屏幕点取元素。占位。</summary>
    [PreserveSig] int ElementFromPoint(WindowInterop.WinPoint pt, out IUIAutomationElement element);

    /// <summary>取焦点元素。占位。</summary>
    [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);

    /// <summary>GetRootElement 带缓存版本。占位。</summary>
    [PreserveSig] int GetRootElementBuildCache(IntPtr cacheRequest, out IUIAutomationElement root);

    /// <summary>ElementFromHandle 带缓存版本。占位。</summary>
    [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, IntPtr cacheRequest, out IUIAutomationElement element);

    /// <summary>ElementFromPoint 带缓存版本。占位。</summary>
    [PreserveSig] int ElementFromPointBuildCache(WindowInterop.WinPoint pt, IntPtr cacheRequest, out IUIAutomationElement element);

    /// <summary>GetFocusedElement 带缓存版本。占位。</summary>
    [PreserveSig] int GetFocusedElementBuildCache(IntPtr cacheRequest, out IUIAutomationElement element);

    /// <summary>造 TreeWalker。占位。</summary>
    [PreserveSig] int CreateTreeWalker(IntPtr condition, out IntPtr walker);

    /// <summary>ControlViewWalker。占位。</summary>
    [PreserveSig] int GetControlViewWalker(out IntPtr walker);

    /// <summary>ContentViewWalker。占位。</summary>
    [PreserveSig] int GetContentViewWalker(out IntPtr walker);

    /// <summary>RawViewWalker。占位。</summary>
    [PreserveSig] int GetRawViewWalker(out IntPtr walker);

    /// <summary>RawViewCondition。占位。</summary>
    [PreserveSig] int GetRawViewCondition(out IUIAutomationCondition condition);

    /// <summary>ControlViewCondition。占位。</summary>
    [PreserveSig] int GetControlViewCondition(out IUIAutomationCondition condition);

    /// <summary>ContentViewCondition。占位。</summary>
    [PreserveSig] int GetContentViewCondition(out IUIAutomationCondition condition);

    /// <summary>造缓存请求。占位。</summary>
    [PreserveSig] int CreateCacheRequest(out IntPtr cacheRequest);

    /// <summary>造恒真条件。占位。</summary>
    [PreserveSig] int CreateTrueCondition(out IUIAutomationCondition newCondition);

    /// <summary>造恒假条件。占位。</summary>
    [PreserveSig] int CreateFalseCondition(out IUIAutomationCondition newCondition);

    /// <summary>造属性条件（本文件真正要用到的造物：ControlType==Button 那个筛子）。</summary>
    [PreserveSig] int CreatePropertyCondition(int propertyId, object value, out IUIAutomationCondition newCondition);
}
