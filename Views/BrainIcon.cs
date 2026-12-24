using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace NexoraAI.Views;

/// <summary>Icono vectorial de cerebro con destello central (cian) que pulsa mientras el agente razona.</summary>
public sealed partial class BrainIcon : UserControl
{
    private const string BrainData =
        "M12,5 a3,3 0 1 0 -5.997,0.125 a4,4 0 0 0 -2.526,5.77 a4,4 0 0 0 0.556,6.588 A4,4 0 1 0 12,18 Z " +
        "M12,5 a3,3 0 1 1 5.997,0.125 a4,4 0 0 1 2.526,5.77 a4,4 0 0 1 -0.556,6.588 A4,4 0 1 1 12,18 Z " +
        "M15,13 a4.5,4.5 0 0 1 -3,-4 a4.5,4.5 0 0 1 -3,4 " +
        "M17.599,6.5 a3,3 0 0 0 0.399,-1.375 M6.003,5.125 A3,3 0 0 0 6.401,6.5 " +
        "M3.477,10.896 a4,4 0 0 1 0.585,-0.396 M19.938,10.5 a4,4 0 0 1 0.585,0.396 " +
        "M6,18 a4,4 0 0 1 -1.967,-0.516 M19.967,17.484 A4,4 0 0 1 18,18";

    private const string SparkData = "M12,12.6 L12.6,14.4 L14.4,15 L12.6,15.6 L12,17.4 L11.4,15.6 L9.6,15 L11.4,14.4 Z";

    private readonly Path _brain;
    private readonly Path _spark;
    private readonly Storyboard _pulse;

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(BrainIcon), new PropertyMetadata(null, (d, e) => ((BrainIcon)d)._brain.Stroke = (Brush)e.NewValue));

    public static readonly DependencyProperty SparkProperty = DependencyProperty.Register(
        nameof(Spark), typeof(Brush), typeof(BrainIcon), new PropertyMetadata(null, (d, e) => ((BrainIcon)d)._spark.Fill = (Brush)e.NewValue));

    public static readonly DependencyProperty IsAnimatingProperty = DependencyProperty.Register(
        nameof(IsAnimating), typeof(bool), typeof(BrainIcon), new PropertyMetadata(false, (d, e) => ((BrainIcon)d).UpdateAnimation()));

    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public Brush Spark { get => (Brush)GetValue(SparkProperty); set => SetValue(SparkProperty, value); }
    public bool IsAnimating { get => (bool)GetValue(IsAnimatingProperty); set => SetValue(IsAnimatingProperty, value); }

    public BrainIcon()
    {
        _brain = new Path
        {
            Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), BrainData),
            StrokeThickness = 1.7,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x6C, 0x71, 0xC4))
        };
        var transform = new ScaleTransform { CenterX = 12, CenterY = 15 };
        _spark = new Path
        {
            Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), SparkData),
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x2A, 0xA1, 0x98)),
            RenderTransform = transform
        };
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(_brain);
        canvas.Children.Add(_spark);
        Content = new Viewbox { Child = canvas, Stretch = Stretch.Uniform };

        _pulse = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };
        AddAnimation(_spark, "Opacity", 1, 0.25);
        AddAnimation(transform, "ScaleX", 1.25, 0.7);
        AddAnimation(transform, "ScaleY", 1.25, 0.7);
        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => _pulse.Stop();
        // A Storyboard started while Collapsed may not run once shown: restart it on every visibility change.
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateAnimation());
    }

    private void AddAnimation(DependencyObject target, string property, double from, double to)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = new Duration(TimeSpan.FromMilliseconds(700)),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            EnableDependentAnimation = property != "Opacity"
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        _pulse.Children.Add(animation);
    }

    private void UpdateAnimation()
    {
        if (IsAnimating && IsLoaded && Visibility == Visibility.Visible) { _pulse.Stop(); _pulse.Begin(); }
        else { _pulse.Stop(); _spark.Opacity = 1; }
    }
}

