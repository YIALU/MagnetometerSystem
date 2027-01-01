using System.Windows.Controls;

namespace MagnetometerSystem.App.Views;

public partial class OrthogonalityCalibrationView : UserControl
{
    public OrthogonalityCalibrationView()
    {
        InitializeComponent();
    }

    // 从结果表返回单点重采时，先看到当前姿态和记录按钮，重算后直接看到新判定。
    private void OnStepVisibilityChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) StepBody.ScrollToTop();
    }
}
