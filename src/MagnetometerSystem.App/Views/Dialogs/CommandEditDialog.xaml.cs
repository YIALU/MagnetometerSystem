using System.Collections.ObjectModel;
using System.Windows;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.App.Views.Dialogs;

/// <summary>
/// 命令编辑对话框 — 编辑命令名/描述/编码模式（ASCII 模板 / 二进制帧），
/// 二进制帧支持帧头/帧尾/校验���参数支持任意类型与字节序。
/// </summary>
public partial class CommandEditDialog : Window
{
    private readonly DeviceCommand _command;

    public ObservableCollection<CommandParameter> Parameters { get; }

    public CommandParameterType[] ParameterTypes { get; } = System.Enum.GetValues<CommandParameterType>();
    public Endianness[] Endians { get; } = System.Enum.GetValues<Endianness>();
    public ChecksumKind[] ChecksumKinds { get; } = System.Enum.GetValues<ChecksumKind>();

    public CommandEditDialog(DeviceCommand command, string title)
    {
        _command = command;
        Title = title;
        Parameters = new ObservableCollection<CommandParameter>((command.Parameters ?? []).Where(p => p is not null).Select(Clone));

        InitializeComponent();
        DataContext = this;

        NameBox.Text = command.Name;
        DescriptionBox.Text = command.Description;
        ExpectedResponseBox.Text = command.ExpectedResponse;
        ExpectedResponseHex.IsChecked = command.ExpectedResponseIsHex;

        if (command.Encoding == CommandEncoding.AsciiTemplate)
            AsciiRadio.IsChecked = true;
        else if (command.Encoding == CommandEncoding.CtmbsRequest)
        {
            CtmbsRadio.Visibility = Visibility.Visible; // 只有原来就是 CTMBS 的命令才提供，直接确定时保持不变
            CtmbsRadio.IsChecked = true;
        }
        else if (Enum.IsDefined(command.Encoding))
            BinaryRadio.IsChecked = true; // 编码方式无法识别时两个都不选，由用户决定

        TemplateBox.Text = command.Template;
        AppendNewlineCheckBox.IsChecked = command.AppendNewline;

        FrameHeaderBox.Text = command.FrameHeader;
        FrameTailBox.Text = command.FrameTail;
        ChecksumBox.SelectedItem = command.Checksum;

        UpdateModeVisibility();
    }

    // 已保存的命令可能带有写成 null 的选项：去掉后仍可打开编辑，改好再保存。
    private static CommandParameter Clone(CommandParameter p) => new()
    {
        Name = p.Name,
        Key = p.Key,
        Type = p.Type,
        DefaultValue = p.DefaultValue,
        Unit = p.Unit,
        Min = p.Min,
        Max = p.Max,
        EnumOptions = (p.EnumOptions ?? []).Where(o => o is not null).ToList(),
        EnumMap = (p.EnumMap ?? []).Where(c => c is not null).Select(c => new EnumChoice { Label = c.Label ?? "", DeclaredValue = c.DeclaredValue }).ToList(),
        Endian = p.Endian,
        ByteLength = p.ByteLength,
    };

    private void Mode_Checked(object sender, RoutedEventArgs e) => UpdateModeVisibility();

    private void UpdateModeVisibility()
    {
        if (AsciiPanel == null || BinaryPanel == null) return;
        bool isCtmbs = CtmbsRadio.IsChecked == true;
        bool isText = AsciiRadio.IsChecked == true || isCtmbs; // CTMBS 同样只用模板
        AsciiPanel.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
        BinaryPanel.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
        TemplateLabel.Text = isCtmbs ? "命令字:" : "模板:";
        TemplateBox.ToolTip = isCtmbs ? "CTMBS 命令字，例：stp。设备 ID 自动写在前面，其余参数按列出的顺序用 + 接在后面，不替换占位符"
            : "占位符 {key} 会被参数值替换。例：SET_RATE {rate}";
        AppendNewlineCheckBox.Content = isCtmbs ? @"自动追加 \n" : @"自动追加 \r\n";
    }

    private void AddParameter_Click(object sender, RoutedEventArgs e)
    {
        Parameters.Add(new CommandParameter
        {
            Name = "参数" + (Parameters.Count + 1),
            Key = "p" + (Parameters.Count + 1),
            Type = (BinaryRadio.IsChecked == true) ? CommandParameterType.U8 : CommandParameterType.String,
        });
    }

    private void RemoveParameter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is CommandParameter p)
        {
            Parameters.Remove(p);
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            MessageBox.Show("命令名不能为空", "校验");
            return;
        }

        if (AsciiRadio.IsChecked != true && BinaryRadio.IsChecked != true && CtmbsRadio.IsChecked != true)
        {
            MessageBox.Show("请选择编码方式", "校验");
            return;
        }

        if (BinaryRadio.IsChecked == true && ChecksumBox.SelectedItem is null)
        {
            // 原来的值无法识别时下拉框是空的，不能替用户改成“无校验”。
            MessageBox.Show("请选择校验方式", "校验");
            return;
        }

        var keys = new HashSet<string>();
        foreach (var p in Parameters)
        {
            if (string.IsNullOrWhiteSpace(p.Key))
            {
                MessageBox.Show("参数 key 不能为空", "校验");
                return;
            }
            if (!keys.Add(p.Key))
            {
                MessageBox.Show($"参数 key '{p.Key}' 重复", "校验");
                return;
            }
            if (p.Min is { } min && !double.IsFinite(min) || p.Max is { } max && !double.IsFinite(max))
            {
                MessageBox.Show($"参数 '{p.Key}' 的 Min / Max 必须是有限的数值，没有限制时留空", "校验");
                return;
            }
        }

        _command.Name = NameBox.Text.Trim();
        _command.Description = DescriptionBox.Text ?? "";
        _command.ExpectedResponse = ExpectedResponseBox.Text;
        _command.ExpectedResponseIsHex = ExpectedResponseHex.IsChecked == true;
        _command.Encoding = (AsciiRadio.IsChecked == true)
            ? CommandEncoding.AsciiTemplate
            : CtmbsRadio.IsChecked == true ? CommandEncoding.CtmbsRequest : CommandEncoding.BinaryFrame;
        _command.Template = TemplateBox.Text ?? "";
        _command.AppendNewline = AppendNewlineCheckBox.IsChecked ?? true;
        _command.FrameHeader = FrameHeaderBox.Text ?? "";
        _command.FrameTail = FrameTailBox.Text ?? "";
        _command.Checksum = (ChecksumKind)(ChecksumBox.SelectedItem ?? ChecksumKind.None);
        _command.Parameters = Parameters.ToList();

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
