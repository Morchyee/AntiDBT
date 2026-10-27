using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
namespace AntiDbt.Desktop;
internal static class DesktopTheme
{
    internal static bool IsDark(string theme)
    {
        if (theme != "System") return theme != "Light";
        try { return (int?)Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) != 1; }
        catch { return true; }
    }
    internal static void Apply(Window window, string theme, double backgroundOpacity = 0.80)
    {
        if (window is SettingsWindow settings)
        {
            SettingsFluentTheme.Apply(settings, theme);
            return;
        }
        void Brush(string key, string color) => window.Resources[key] = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        
        // Calculate true alpha for Surface backdrop (0% = 0.0 to 100% = 1.0).
        // Minimum alpha of 1 (0.39% opacity, visually 100% transparent) prevents mouse hit-test click-through on Windows.
        double opacity = Math.Clamp(backgroundOpacity, 0.0, 1.0);
        byte alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 1, 255);
        Color surfaceColor = Color.FromArgb(alpha, 0x25, 0x26, 0x29);
        window.Resources["Surface"] = new SolidColorBrush(surfaceColor);

        byte strokeAlpha = (byte)Math.Clamp((int)Math.Round(Math.Max(0.35, opacity) * 255.0), 60, 255);
        Color strokeColor = Color.FromArgb(strokeAlpha, 0x55, 0x57, 0x5B);
        window.Resources["Stroke"] = new SolidColorBrush(strokeColor);

        Brush("ToolbarBackground", "#2B2D30");
        Brush("ToolbarStroke", "#3E4044");
        Brush("LanguageBox", "#383A3E");
        Brush("ButtonBackground", "#3D3F43");
        Brush("ButtonHover", "#505257");
        Brush("ButtonPressed", "#333538");
        Brush("ButtonBorder", "#55575B");
        Brush("ButtonHoverBorder", "#6A6C72");
        Brush("FocusStroke", "#8E9298");

        Brush("Card", "#2B2D30");
        Brush("Input", "#383A3E");
        Brush("Ink", "#F0F0F1");
        Brush("Muted", "#B7B9BE");
        Brush("Accent", "#55575B");
        Brush("Hover", "#505257");
        Brush("Selected", "#505257");
        var resources = (ResourceDictionary)XamlReader.Parse("""
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Style TargetType="Button">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Background" Value="{DynamicResource ButtonBackground}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ButtonBorder}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="Padding" Value="9,3"/>
    <Setter Property="Margin" Value="2"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="MinHeight" Value="26"/>
    <Setter Property="FontSize" Value="12"/>
    <Setter Property="HorizontalContentAlignment" Value="Center"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border x:Name="frame" CornerRadius="6" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter Property="Background" Value="{DynamicResource ButtonHover}"/>
              <Setter TargetName="frame" Property="BorderBrush" Value="{DynamicResource ButtonHoverBorder}"/>
            </Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="frame" Property="BorderBrush" Value="{DynamicResource FocusStroke}"/>
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter Property="Background" Value="{DynamicResource ButtonPressed}"/>
              <Setter Property="Opacity" Value="0.85"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter Property="Opacity" Value="0.45"/>
              <Setter Property="Foreground" Value="{DynamicResource Muted}"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="TextBox">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Background" Value="{DynamicResource Input}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ButtonBorder}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="CaretBrush" Value="{DynamicResource Ink}"/>
    <Setter Property="Padding" Value="8,5"/>
    <Setter Property="Margin" Value="0,4,0,8"/>
    <Setter Property="MinHeight" Value="30"/>
    <Setter Property="FontSize" Value="12"/>
  </Style>
  <Style TargetType="PasswordBox">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Background" Value="{DynamicResource Input}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ButtonBorder}"/>
    <Setter Property="Padding" Value="8,5"/>
    <Setter Property="Margin" Value="0,4,0,8"/>
    <Setter Property="MinHeight" Value="30"/>
  </Style>
  <Style TargetType="ComboBox">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Background" Value="{DynamicResource Input}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ButtonBorder}"/>
    <Setter Property="Padding" Value="8,5"/>
    <Setter Property="Margin" Value="0,4,0,8"/>
    <Setter Property="MinHeight" Value="30"/>
  </Style>
  <Style TargetType="CheckBox">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Margin" Value="0,6,8,10"/>
  </Style>
  <Style TargetType="ListBox">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Background" Value="{DynamicResource Card}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ButtonBorder}"/>
  </Style>
  <Style TargetType="ListBoxItem">
    <Setter Property="Padding" Value="8,6"/>
    <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="{DynamicResource ButtonHover}"/>
        <Setter Property="Foreground" Value="#FFFFFF"/>
      </Trigger>
      <Trigger Property="IsSelected" Value="True">
        <Setter Property="Background" Value="{DynamicResource Selected}"/>
        <Setter Property="Foreground" Value="#FFFFFF"/>
      </Trigger>
    </Style.Triggers>
  </Style>
  <Style TargetType="ContextMenu">
    <Setter Property="Background" Value="{DynamicResource Card}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ButtonBorder}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="Padding" Value="4"/>
  </Style>
  <Style TargetType="MenuItem">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Padding" Value="8,4"/>
  </Style>
  <Style TargetType="Separator">
    <Setter Property="Background" Value="{DynamicResource ButtonBorder}"/>
    <Setter Property="Height" Value="1"/>
    <Setter Property="Margin" Value="2,4"/>
  </Style>
  <Style TargetType="ToolTip">
    <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
    <Setter Property="Background" Value="{DynamicResource Card}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ButtonBorder}"/>
    <Setter Property="BorderThickness" Value="1"/>
  </Style>
  <Style x:Key="ScrollBarTrackButton" TargetType="RepeatButton">
    <Setter Property="OverridesDefaultStyle" Value="True"/>
    <Setter Property="IsTabStop" Value="False"/>
    <Setter Property="Focusable" Value="False"/>
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="RepeatButton">
          <Border Background="{TemplateBinding Background}" Width="{TemplateBinding Width}" Height="{TemplateBinding Height}"/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="ScrollBarThumb" TargetType="Thumb">
    <Setter Property="OverridesDefaultStyle" Value="True"/>
    <Setter Property="IsTabStop" Value="False"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Thumb">
          <Border x:Name="thumbBorder" Background="{DynamicResource Muted}" Opacity="0.35" CornerRadius="4" Margin="1"/>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="thumbBorder" Property="Background" Value="{DynamicResource Hover}"/>
              <Setter TargetName="thumbBorder" Property="Opacity" Value="0.80"/>
            </Trigger>
            <Trigger Property="IsDragging" Value="True">
              <Setter TargetName="thumbBorder" Property="Background" Value="{DynamicResource FocusStroke}"/>
              <Setter TargetName="thumbBorder" Property="Opacity" Value="1.0"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="ScrollBar">
    <Setter Property="SnapsToDevicePixels" Value="True"/>
    <Setter Property="OverridesDefaultStyle" Value="True"/>
    <Style.Triggers>
      <Trigger Property="Orientation" Value="Vertical">
        <Setter Property="Width" Value="8"/>
        <Setter Property="MinWidth" Value="8"/>
        <Setter Property="Template">
          <Setter.Value>
            <ControlTemplate TargetType="ScrollBar">
              <Grid Background="Transparent">
                <Track x:Name="PART_Track" IsDirectionReversed="True">
                  <Track.DecreaseRepeatButton>
                    <RepeatButton Command="ScrollBar.PageUpCommand" Style="{StaticResource ScrollBarTrackButton}"/>
                  </Track.DecreaseRepeatButton>
                  <Track.Thumb>
                    <Thumb Style="{StaticResource ScrollBarThumb}"/>
                  </Track.Thumb>
                  <Track.IncreaseRepeatButton>
                    <RepeatButton Command="ScrollBar.PageDownCommand" Style="{StaticResource ScrollBarTrackButton}"/>
                  </Track.IncreaseRepeatButton>
                </Track>
              </Grid>
            </ControlTemplate>
          </Setter.Value>
        </Setter>
      </Trigger>
      <Trigger Property="Orientation" Value="Horizontal">
        <Setter Property="Height" Value="8"/>
        <Setter Property="MinHeight" Value="8"/>
        <Setter Property="Template">
          <Setter.Value>
            <ControlTemplate TargetType="ScrollBar">
              <Grid Background="Transparent">
                <Track x:Name="PART_Track" IsDirectionReversed="False">
                  <Track.DecreaseRepeatButton>
                    <RepeatButton Command="ScrollBar.PageLeftCommand" Style="{StaticResource ScrollBarTrackButton}"/>
                  </Track.DecreaseRepeatButton>
                  <Track.Thumb>
                    <Thumb Style="{StaticResource ScrollBarThumb}"/>
                  </Track.Thumb>
                  <Track.IncreaseRepeatButton>
                    <RepeatButton Command="ScrollBar.PageRightCommand" Style="{StaticResource ScrollBarTrackButton}"/>
                  </Track.IncreaseRepeatButton>
                </Track>
              </Grid>
            </ControlTemplate>
          </Setter.Value>
        </Setter>
      </Trigger>
    </Style.Triggers>
  </Style>
</ResourceDictionary>
""");
        // Replacing the theme dictionary keeps dynamic resources live without accumulating styles.
        window.Resources.MergedDictionaries.Clear(); window.Resources.MergedDictionaries.Add(resources);
        window.FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"); window.FontSize = 13;
        window.SetResourceReference(Control.ForegroundProperty, "Ink");
        if (window is not MainWindow)
            window.SetResourceReference(Control.BackgroundProperty, "Surface");
        else
            window.Background = Brushes.Transparent;
    }
    internal static Border Card(UIElement child, Thickness? padding = null)
    {
        var border = new Border { Child = child, Padding = padding ?? new Thickness(14), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 12) };
        border.SetResourceReference(Border.BackgroundProperty, "Card"); border.SetResourceReference(Border.BorderBrushProperty, "ButtonBorder"); return border;
    }
    internal static TextBlock Note(string text) { var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) }; note.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return note; }
}
