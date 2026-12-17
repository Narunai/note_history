using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace NotMEM.App.Windows;

public sealed class BlinkTargetOptionVm
{
    public required string TabName { get; init; }
    public string? FilePath { get; init; }
    public required bool IsCurrentlyOpen { get; init; }

    public string DisplayTitle => TabName;
    public string SubLabel => !string.IsNullOrWhiteSpace(FilePath)
        ? FilePath
        : "แท็บชั่วคราว (จะเก็บสำรองเนื้อหาไว้ให้เปิดใหม่ได้)";
    public string BadgeText => IsCurrentlyOpen
        ? (!string.IsNullOrWhiteSpace(FilePath) ? "เปิดอยู่ · มีไฟล์" : "เปิดอยู่")
        : "ไฟล์ประวัติ";
}

public partial class BlinkTargetDialog : Window
{
    public string Keyword => KeywordTextBox.Text.Trim();
    public BlinkTargetOptionVm? SelectedTarget { get; private set; }

    public BlinkTargetDialog(string initialKeyword, IReadOnlyList<BlinkTargetOptionVm> options)
    {
        InitializeComponent();
        KeywordTextBox.Text = initialKeyword;
        TargetsListBox.ItemsSource = options;
        NoTargetsText.Visibility = options.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (options.Count > 0)
            TargetsListBox.SelectedIndex = 0;

        Loaded += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(KeywordTextBox.Text))
                KeywordTextBox.Focus();
        };
    }

    private void PickFileFromDisk_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "เลือกไฟล์ .txt ปลายทางสำหรับ Blink",
            Filter = "Text Files (*.txt;*.md;*.log;*.csv;*.json)|*.txt;*.md;*.log;*.csv;*.json|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            if (string.IsNullOrWhiteSpace(Keyword))
            {
                MessageBox.Show("กรุณาระบุข้อความ/คำสำหรับ Blink ก่อนครับ", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SelectedTarget = new BlinkTargetOptionVm
            {
                TabName = Path.GetFileName(dlg.FileName),
                FilePath = dlg.FileName,
                IsCurrentlyOpen = false
            };
            DialogResult = true;
        }
    }

    private void TargetsListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        AcceptCurrentSelection();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        AcceptCurrentSelection();
    }

    private void AcceptCurrentSelection()
    {
        if (string.IsNullOrWhiteSpace(Keyword))
        {
            MessageBox.Show("กรุณากรอกข้อความหรือคำที่จะใช้ Blink ครับ", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Information);
            KeywordTextBox.Focus();
            return;
        }

        if (TargetsListBox.SelectedItem is not BlinkTargetOptionVm vm)
        {
            MessageBox.Show("กรุณาเลือกแท็บหรือไฟล์ปลายทาง", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SelectedTarget = vm;
        DialogResult = true;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && TargetsListBox.SelectedItem is not null)
        {
            AcceptCurrentSelection();
            e.Handled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
