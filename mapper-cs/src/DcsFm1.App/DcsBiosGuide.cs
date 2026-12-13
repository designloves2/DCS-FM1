using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DcsFm1.Core.DcsBios;

namespace DcsFm1.App;

/// <summary>Shown instead of DCS mode while DCS-BIOS is not installed: what is missing and how to install it.</summary>
public sealed class DcsBiosGuide : Window
{
    private const string Releases = "https://github.com/DCS-Skunkworks/dcs-bios/releases/latest";
    private const string ExportLine = @"dofile(lfs.writedir() .. [[Scripts\DCS-BIOS\BIOS.lua]])";

    public DcsBiosGuide(Func<bool> recheck)
    {
        Title = "DCS-BIOS 설치 안내";
        Width = 640; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        DarkTitleBar.Apply(this);
        Background = (Brush)FindResource("Win");
        Foreground = (Brush)FindResource("Fg");
        FontSize = 13;

        string bios = Catalog.DefaultDir;
        string scripts = Path.GetDirectoryName(bios)!;
        var root = new StackPanel { Margin = new Thickness(22) };
        TextBlock Text(string s, double top = 0, bool muted = false) => new()
        {
            Text = s, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 6),
            Foreground = (Brush)FindResource(muted ? "Muted" : "Fg"),
        };
        Button Button(string s, Action click)
        {
            var b = new Button { Content = s, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (_, _) => click();
            return b;
        }

        root.Children.Add(new TextBlock { Text = "DCS 모드를 쓰려면 DCS-BIOS가 필요합니다", FontSize = 18, FontWeight = FontWeights.Bold });
        root.Children.Add(Text("설치하기 전까지는 매크로 모드만 쓸 수 있습니다.", 4, muted: true));

        root.Children.Add(Text("① DCS-BIOS 압축 파일(DCS-BIOS_….zip)을 내려받습니다.", 14));
        root.Children.Add(Button("내려받기 페이지 열기", () => Open(Releases)));

        root.Children.Add(Text("② 압축을 풀어 나온 DCS-BIOS 폴더를 아래 Scripts 폴더 안에 넣습니다.", 14));
        root.Children.Add(Text(scripts, muted: true));
        root.Children.Add(Button("Scripts 폴더 열기", () => { Directory.CreateDirectory(scripts); Open(scripts); }));

        root.Children.Add(Text("③ 같은 폴더의 Export.lua 파일에 아래 한 줄을 추가합니다. 파일이 없으면 새로 만듭니다. 이미 있는 줄은 지우지 마세요.", 14));
        root.Children.Add(new TextBox { Text = ExportLine, IsReadOnly = true, Margin = new Thickness(0, 0, 0, 6) });
        root.Children.Add(Button("이 줄 복사", () => Clipboard.SetText(ExportLine)));

        root.Children.Add(Text("④ DCS를 다시 시작한 뒤 「다시 확인」을 누릅니다.", 14));
        var result = Text("", 8);
        result.Foreground = (Brush)FindResource("Accent");
        var check = Button("다시 확인", () =>
        {
            if (recheck()) Close();
            else result.Text = $"아직 찾지 못했습니다: {Path.Combine(bios, "doc", "json")}";
        });
        check.Style = (Style)FindResource("Primary");
        root.Children.Add(check);
        root.Children.Add(result);
        Content = root;
    }

    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}
