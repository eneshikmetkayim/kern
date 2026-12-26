using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using SentinelDriver.App.ViewModels;

namespace SentinelDriver.App.Views;

public partial class WizardView : UserControl
{
    public WizardView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldVm)
            oldVm.WizardStepDirectionChanged -= AnimateStepTransition;
        if (e.NewValue is MainViewModel newVm)
            newVm.WizardStepDirectionChanged += AnimateStepTransition;
    }

    private void AnimateStepTransition(int direction)
    {
        if (DataContext is MainViewModel vm && (vm.AnimationMode == "Reduced" || (vm.AnimationMode == "System" && !SystemParameters.ClientAreaAnimation)))
            return;

        double fromX = direction >= 0 ? 24 : -24;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation
        {
            From = fromX,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        slide.Completed += (_, _) =>
        {
            WizardSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
            WizardSlideTransform.X = 0;
        };

        var fade = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        fade.Completed += (_, _) =>
        {
            WizardStepHost.BeginAnimation(OpacityProperty, null);
            WizardStepHost.Opacity = 1.0;
        };

        WizardSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, slide);
        WizardStepHost.BeginAnimation(OpacityProperty, fade);
    }
}
