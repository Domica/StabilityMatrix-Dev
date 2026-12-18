namespace StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;

public class LatentNodeConnection : NodeConnectionBase;

public class VAENodeConnection : NodeConnectionBase;

public class ImageNodeConnection : NodeConnectionBase;

public class AudioNodeConnection : NodeConnectionBase;

public class ImageMaskConnection : NodeConnectionBase;

public class UpscaleModelNodeConnection : NodeConnectionBase;

public class ModelNodeConnection : NodeConnectionBase;

public class ConditioningNodeConnection : NodeConnectionBase;

public class ClipNodeConnection : NodeConnectionBase;

public class ControlNetNodeConnection : NodeConnectionBase;

public class ClipVisionNodeConnection : NodeConnectionBase;

public class ClipVisionOutputNodeConnection : NodeConnectionBase;

public class SamplerNodeConnection : NodeConnectionBase;

public class SigmasNodeConnection : NodeConnectionBase;

public class StringNodeConnection : NodeConnectionBase;

public class BboxDetectorNodeConnection : NodeConnectionBase;

public class SegmDetectorNodeConnection : NodeConnectionBase;

public class SamModelNodeConnection : NodeConnectionBase;

public class GuiderNodeConnection : NodeConnectionBase;

public class NoiseNodeConnection : NodeConnectionBase;

public class VideoNodeConnection : NodeConnectionBase;

public class IntNodeConnection : NodeConnectionBase;

public class Sam2ModelNodeConnection : NodeConnectionBase;

public class Sam2InferenceStateNodeConnection : NodeConnectionBase;

/// <summary>
/// ReActor FACE_MODEL connection
/// </summary>
public class FaceModelNodeConnection : NodeConnectionBase;

/// <summary>
/// ReActor OPTIONS connection (face order / gender filter settings)
/// </summary>
public class ReActorOptionsNodeConnection : NodeConnectionBase;
