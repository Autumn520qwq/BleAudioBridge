// UseWindowsForms 会把 System.Drawing / System.Windows.Forms 加进全局 using，
// 和 WPF 的同名类型打架。这里把 WPF 侧的类型固定回来。
global using Application = System.Windows.Application;
global using Color = System.Windows.Media.Color;
global using MouseEventArgs = System.Windows.Input.MouseEventArgs;
global using MessageBox = System.Windows.MessageBox;
global using MessageBoxButton = System.Windows.MessageBoxButton;
global using MessageBoxImage = System.Windows.MessageBoxImage;
global using Clipboard = System.Windows.Clipboard;
