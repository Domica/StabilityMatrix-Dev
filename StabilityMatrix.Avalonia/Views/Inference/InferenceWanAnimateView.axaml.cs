using Avalonia.Controls;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls.Dock;

namespace StabilityMatrix.Avalonia.Views.Inference;

[RegisterTransient<InferenceWanAnimateView>]
public partial class InferenceWanAnimateView : DockUserControlBase
{
    public InferenceWanAnimateView()
    {
        InitializeComponent();
    }
}
