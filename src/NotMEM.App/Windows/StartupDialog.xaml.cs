using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using NotMEM.Core.Models;

namespace NotMEM.App.Windows;

public partial class StartupDialog : Window
{
    private readonly string _dataRoot;

    public string? SelectedFilePath { get; private set; }

    public StartupDialog(IReadOnlyList<TrackedFileRecord> recentFiles, string dataRoot)
    {
        InitializeComponent();
        _dataRoot = dataRoot;

        var existing = recentFiles.Where(r => File.Exists(r.FullPath)).ToList();
        RecentFilesList.ItemsSource = existing;
        NoRecentText.Visibility = existing.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenExisting_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "เลือกไฟล์ข้อความเพื่อเปิดใน Notepad",
            Filter = "Text Files (*.txt;*.md;*.log;*.csv;*.json)|*.txt;*.md;*.log;*.csv;*.json|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            SelectedFilePath = dlg.FileName;
            DialogResult = true;
        }
    }

    private void CreateNew_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "สร้างไฟล์โน้ตใหม่",
            Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*",
            DefaultExt = ".txt",
            FileName = $"Note_{DateTime.Now:yyyyMMdd_HHmm}.txt"
        };

        if (dlg.ShowDialog(this) == true)
        {
            if (!File.Exists(dlg.FileName))
            {
                File.WriteAllText(dlg.FileName, string.Empty);
            }
            SelectedFilePath = dlg.FileName;
            DialogResult = true;
        }
    }

    private void RecentFilesList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RecentFilesList.SelectedItem is TrackedFileRecord rec && File.Exists(rec.FullPath))
        {
            SelectedFilePath = rec.FullPath;
            DialogResult = true;
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_dataRoot);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_dataRoot}\"") { UseShellExecute = true });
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
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
