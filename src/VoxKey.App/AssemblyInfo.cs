using System.Runtime.CompilerServices;

// The UI preview tool renders VoxKey's own windows and probes its Win32 helpers; both are
// internal on purpose, and the tool is not shipped.
[assembly: InternalsVisibleTo("VoxKey.UiPreview")]
