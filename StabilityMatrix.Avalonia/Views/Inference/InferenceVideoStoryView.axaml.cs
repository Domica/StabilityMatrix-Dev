using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls.Dock;

namespace StabilityMatrix.Avalonia.Views.Inference;

[RegisterTransient<InferenceVideoStoryView>]
public partial class InferenceVideoStoryView : DockUserControlBase
{
    public InferenceVideoStoryView()
    {
        InitializeComponent();
    }
}
