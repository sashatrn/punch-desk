using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class ReceiptPreviewDialog : Window
{
    internal ReceiptPreviewDialog(ReceiptPrintout receipt)
    {
        InitializeComponent();
        using var preview = new MemoryStream(receipt.PreviewPng);
        var image = new Bitmap(preview);
        ReceiptImage.Width = receipt.WidthMm * 96 / 25.4;
        ReceiptImage.Source = image;
        Closed += (_, _) => image.Dispose();
    }

    private void ClosePreview(object? sender, RoutedEventArgs e) => Close();
}
