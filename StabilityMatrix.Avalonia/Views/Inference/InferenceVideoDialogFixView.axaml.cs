using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;

namespace StabilityMatrix.Avalonia.Views.Inference;

[RegisterTransient<InferenceVideoDialogFixView>]
public partial class InferenceVideoDialogFixView : UserControlBase
{
    public InferenceVideoDialogFixView()
    {
        InitializeComponent();
    }
}
