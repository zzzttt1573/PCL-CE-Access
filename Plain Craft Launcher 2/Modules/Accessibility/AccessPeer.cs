using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PCL;

/// <summary>
/// 自绘控件实现此接口后，即可通过 <see cref="AccessPeer"/> 暴露给读屏软件，并支持空格 / 回车激活。
/// </summary>
public interface IAccessibleControl
{
    /// <summary>UIA 控件类型，例如按钮、复选框。</summary>
    AutomationControlType AccessControlType { get; }

    /// <summary>读屏朗读的主名称。AutomationProperties.Name 优先于此值。</summary>
    string? AccessName { get; }

    /// <summary>控件上直接可见的补充信息（如列表项副标题、标签、模组简介）。会合并进 UIA Name，确保争渡等不读 HelpText 的读屏也能朗读。</summary>
    string? AccessDescription => null;

    /// <summary>悬停提示等次要说明，通过 UIA HelpText 暴露，不拼接在名称里以免影响复选框等控件的状态朗读顺序。</summary>
    string? AccessHelpText => null;

    /// <summary>复选状态；不是复选控件时返回 null。</summary>
    ToggleState? AccessToggleState => null;

    /// <summary>单选状态；不是单选控件时返回 null。</summary>
    bool? AccessIsSelected => null;

    /// <summary>是否把内部子元素也暴露给读屏。纯按钮返回 false，避免重复朗读内部文字。</summary>
    bool AccessExposeChildren => false;

    /// <summary>执行与鼠标左键单击相同的操作。</summary>
    void AccessInvoke();
}

/// <summary>
/// 通用的自绘控件 UIA 节点。
/// </summary>
public sealed class AccessPeer(FrameworkElement owner)
    : FrameworkElementAutomationPeer(owner), IInvokeProvider, IToggleProvider, ISelectionItemProvider
{
    private IAccessibleControl Control => (IAccessibleControl)Owner;

    protected override AutomationControlType GetAutomationControlTypeCore() =>
        AccessList.GetRoleFor(Owner) ?? Control.AccessControlType;

    protected override string GetClassNameCore() => Owner.GetType().Name;

    protected override string GetNameCore()
    {
        var name = base.GetNameCore()?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name)) name = Control.AccessName?.Trim() ?? "";
        // 争渡等读屏默认不朗读 UIA HelpText，将控件上直接可见的副标题/说明合并进 Name，
        // 确保 NVDA、争渡、讲述人等读屏都能一致读出。
        var description = CollectVisibleDescription();
        if (string.IsNullOrWhiteSpace(description)) return name;
        if (string.IsNullOrWhiteSpace(name)) return description;
        return string.Equals(name, description, StringComparison.Ordinal) ? name : $"{name}，{description}";
    }

    protected override string GetHelpTextCore() => Control.AccessHelpText?.Trim() ?? "";

    private string CollectVisibleDescription()
    {
        // 只读取显式绑定的 AutomationProperties.HelpText（如启动按钮下方的实例名称），
        // 不调用 base.GetHelpTextCore()（WPF 默认会回退到 ToolTip，导致悬停提示重复出现在 Name 和 HelpText）。
        var explicitHelp = AutomationProperties.GetHelpText(Owner)?.Trim();
        var desc = Control.AccessDescription?.Trim();
        var listLabel = AccessList.GetLabelFor(Owner)?.Trim();
        return string.Join("，",
            new[] { explicitHelp, desc, listLabel }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override List<AutomationPeer>? GetChildrenCore() =>
        Control.AccessExposeChildren ? base.GetChildrenCore() : null;

    public override object? GetPattern(PatternInterface patternInterface)
    {
        switch (patternInterface)
        {
            case PatternInterface.Toggle when Control.AccessToggleState is not null:
            case PatternInterface.SelectionItem when Control.AccessIsSelected is not null:
            case PatternInterface.Invoke when Control.AccessToggleState is null && Control.AccessIsSelected is null:
                return this;
            default:
                return base.GetPattern(patternInterface);
        }
    }

    private void InvokeLater()
    {
        if (!IsEnabled()) throw new ElementNotEnabledException();
        // 异步执行，避免点击后弹出模态对话框时卡住读屏的 UIA 调用
        Owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => AccessHelper.Activate(Control));
    }

    // IInvokeProvider
    void IInvokeProvider.Invoke() => InvokeLater();

    // IToggleProvider
    ToggleState IToggleProvider.ToggleState => Control.AccessToggleState ?? ToggleState.Off;
    void IToggleProvider.Toggle() => InvokeLater();

    // ISelectionItemProvider
    bool ISelectionItemProvider.IsSelected => Control.AccessIsSelected == true;
    IRawElementProviderSimple? ISelectionItemProvider.SelectionContainer => null;

    void ISelectionItemProvider.Select()
    {
        if (Control.AccessIsSelected != true) InvokeLater();
    }

    void ISelectionItemProvider.AddToSelection() => ((ISelectionItemProvider)this).Select();

    void ISelectionItemProvider.RemoveFromSelection() =>
        throw new InvalidOperationException("单选项不能取消选择");
}

/// <summary>
/// 自绘控件无障碍的公共逻辑。
/// </summary>
public static class AccessHelper
{
    /// <summary>
    /// 为控件类型注册键盘激活（空格 / 回车），并让它可以获得焦点。在控件的静态构造函数里调用。
    /// </summary>
    public static void RegisterControl(Type type, bool focusable = true)
    {
        EventManager.RegisterClassHandler(type, UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown));
        if (focusable)
            UIElement.FocusableProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(true));
    }

    private static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || sender is not IAccessibleControl control) return;
        // 只处理控件自身获得焦点时的按键，避免内部文本框里按回车误触发
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key is not (Key.Space or Key.Enter)) return;
        e.Handled = true;
        Activate(control);
    }

    /// <summary>
    /// 激活控件，并把状态变化通知读屏。
    /// </summary>
    public static void Activate(IAccessibleControl control)
    {
        var element = (UIElement)control;
        if (!element.IsEnabled || !element.IsVisible) return;
        var oldToggle = control.AccessToggleState;
        var oldSelected = control.AccessIsSelected;
        try
        {
            control.AccessInvoke();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Access] 激活控件失败：" + control.AccessName);
            return;
        }

        var peer = UIElementAutomationPeer.FromElement(element);
        if (peer is null) return;
        var newToggle = control.AccessToggleState;
        if (oldToggle is not null && newToggle is not null && oldToggle != newToggle)
            peer.RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty, oldToggle, newToggle);
        var newSelected = control.AccessIsSelected;
        if (oldSelected is not null && newSelected is not null && oldSelected != newSelected)
        {
            peer.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, oldSelected,
                newSelected);
            if (newSelected == true)
                peer.RaiseAutomationEvent(AutomationEvents.SelectionItemPatternOnElementSelected);
        }
    }

    /// <summary>
    /// 构造一个模拟的鼠标左键抬起事件参数，用于复用控件原有的点击逻辑。
    /// </summary>
    public static MouseButtonEventArgs FakeLeftUp(UIElement source) =>
        new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent,
            Source = source
        };

    /// <summary>
    /// 把复选状态转换为 UIA 的 ToggleState。
    /// </summary>
    public static ToggleState ToToggleState(bool? value) => value switch
    {
        true => ToggleState.On,
        false => ToggleState.Off,
        null => ToggleState.Indeterminate
    };

    private static readonly Dictionary<string, string> iconNames = new()
    {
        ["refresh-cw"] = "刷新", ["info"] = "详情", ["x"] = "关闭", ["trash-2"] = "删除",
        ["rotate-ccw"] = "重置", ["save"] = "保存", ["folder-open"] = "打开文件夹", ["heart"] = "收藏",
        ["heart-filled"] = "取消收藏", ["download"] = "下载", ["copy"] = "复制", ["settings"] = "设置",
        ["pencil"] = "编辑", ["share-2"] = "分享", ["play"] = "启动", ["globe"] = "网页",
        ["earth"] = "网页", ["external-link"] = "在浏览器中打开", ["circle-minus"] = "移除",
        ["circle-plus"] = "添加", ["circle-check"] = "确认", ["upload"] = "上传", ["folder-plus"] = "新建文件夹",
        ["arrow-left"] = "上一页", ["arrow-right"] = "下一页", ["chevron-left"] = "上一页",
        ["chevron-right"] = "下一页", ["chevrons-left"] = "第一页", ["user-plus"] = "添加账号",
        ["log-out"] = "退出登录", ["minus"] = "最小化", ["circle-help"] = "帮助", ["list"] = "列表",
        ["arrow-up-down"] = "排序", ["power"] = "关闭", ["link-2"] = "链接", ["link-2-off"] = "取消链接",
        ["arrow-up-to-line"] = "回到顶部"
    };

    /// <summary>
    /// 根据 SVG 图标名猜测一个可读名称，仅在控件没有其他名称时使用。
    /// </summary>
    public static string? IconName(string? svgIcon)
    {
        if (string.IsNullOrEmpty(svgIcon)) return null;
        var key = svgIcon[(svgIcon.LastIndexOf('/') + 1)..];
        return iconNames.GetValueOrDefault(key);
    }

    /// <summary>
    /// 查找控件旁边的标签文字。PCL 的设置项一般是「Grid 同一行，左列 TextBlock，右列控件」，
    /// 也有横向 StackPanel 里「TextBlock 在前，控件在后」的写法。会向上找几层父元素，但不越过卡片。
    /// </summary>
    public static string? FindLabel(FrameworkElement element)
    {
        DependencyObject current = element;
        for (var level = 0; level < 4; level++)
        {
            var parent = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
            if (parent is null || current is not UIElement currentElement) break;
            switch (parent)
            {
                case Grid grid:
                {
                    var row = Grid.GetRow(currentElement);
                    var column = Grid.GetColumn(currentElement);
                    string? best = null;
                    var bestColumn = -1;
                    foreach (UIElement child in grid.Children)
                    {
                        var childColumn = Grid.GetColumn(child);
                        if (Grid.GetRow(child) != row || childColumn >= column || childColumn <= bestColumn)
                            continue;
                        // 标签可能是单独的 TextBlock，也可能是横向 StackPanel 里的第一个 TextBlock（后面跟着重置按钮等）
                        var text = child switch
                        {
                            TextBlock textBlock when IsLabelText(textBlock) => textBlock.Text,
                            StackPanel { Orientation: Orientation.Horizontal, Visibility: Visibility.Visible } stack =>
                                stack.Children.OfType<TextBlock>().FirstOrDefault(IsLabelText)?.Text,
                            _ => null
                        };
                        if (text is null) continue;
                        best = text;
                        bestColumn = childColumn;
                    }

                    if (best is not null) return best.Trim();
                    break;
                }
                case StackPanel { Orientation: Orientation.Horizontal } panel:
                {
                    for (var i = panel.Children.IndexOf(currentElement) - 1; i >= 0; i--)
                        if (panel.Children[i] is TextBlock textBlock && IsLabelText(textBlock))
                            return textBlock.Text.Trim();
                    break;
                }
            }

            if (parent is MyCard or Page or Window) break;
            current = parent;
        }

        return null;
    }

    private static bool IsLabelText(TextBlock textBlock) =>
        textBlock.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(textBlock.Text) &&
        textBlock.Text.Any(char.IsLetterOrDigit);

    /// <summary>
    /// 计算文本框的名称。
    /// </summary>
    public static string? TextBoxName(MyTextBox textBox)
    {
        // 可编辑下拉框内部的文本框，使用下拉框的名称
        if (textBox.TemplatedParent is MyComboBox comboBox) return ComboBoxName(comboBox);
        // 搜索框内部的文本框
        DependencyObject? current = textBox;
        for (var i = 0; i < 12 && current is not null; i++)
        {
            current = VisualTreeHelper.GetParent(current);
            if (current is MySearchBox searchBox)
                return NonEmpty(searchBox.HintText) ?? "搜索";
            // 输入弹窗里的文本框，使用弹窗标题
            if (current is MyMsgInput input)
                return NonEmpty(input.LabTitle.Text);
        }

        return FindLabel(textBox) ?? NonEmpty(textBox.HintText) ?? ShortToolTip(textBox.ToolTip);
    }

    /// <summary>
    /// 计算下拉框的名称。
    /// </summary>
    public static string? ComboBoxName(MyComboBox comboBox) =>
        FindLabel(comboBox) ?? NonEmpty(comboBox.HintText) ?? ShortToolTip(comboBox.ToolTip);

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // 长提示本来就会作为说明文字朗读，不适合再当名称
    private static string? ShortToolTip(object? toolTip) =>
        NonEmpty(ToolTipText(toolTip)) is { Length: <= 20 } text ? text : null;

    /// <summary>
    /// 从 ToolTip 中取出文本。
    /// </summary>
    public static string? ToolTipText(object? toolTip) => toolTip switch
    {
        string s => s,
        System.Windows.Controls.ToolTip { Content: string s } => s,
        _ => null
    };
}
