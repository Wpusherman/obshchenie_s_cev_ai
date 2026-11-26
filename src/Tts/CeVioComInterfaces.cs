using System.Runtime.InteropServices;

namespace Tajva.Tts;

[ComImport]
[Guid("5318f2d5-9973-4a11-a2d7-80fb823b7f9f")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IServiceControl2V40
{
    string HostVersion { get; }
    string InterfaceVersion { get; }
    bool IsHostStarted { get; }
    int StartHost(bool noWait);
    void CloseHost(int mode);
}

[ComImport]
[Guid("37f03f6e-9c51-4e32-bf31-761c6bc87aac")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IStringArray2
{
    int Length { get; }
    string At(int index);
    IStringArray2 Duplicate();
}

[ComImport]
[Guid("0fb8c1a2-4895-4ef1-9ac5-71cc45ec61b9")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITalkerComponent2
{
    string Id { get; }
    string Name { get; }
    uint Value { get; set; }
}

[ComImport]
[Guid("50d7ab4e-0d5e-4fce-b809-e784c58e5355")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITalkerComponentArray2
{
    int Length { get; }
    ITalkerComponent2 At(int index);
    ITalkerComponent2 ByName(string name);
    ITalkerComponentArray2 Duplicate();
}

[ComImport]
[Guid("ee2e846d-0120-4a31-a95b-14004d7cf730")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ISpeakingState2
{
    bool IsSucceeded { get; }
    bool IsCompleted { get; }
    void Wait();
    void Wait(double timeout);
}

[ComImport]
[Guid("38c647a8-39ec-433e-94c2-83e532f10ca1")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITalker2V40
{
    uint Volume { get; set; }
    uint Speed { get; set; }
    uint Tone { get; set; }
    uint Alpha { get; set; }
    uint ToneScale { get; set; }
    ITalkerComponentArray2 Components { get; }
    string Cast { get; set; }
    IStringArray2 AvailableCasts { get; }
    ISpeakingState2 Speak(string text);
    bool Stop();
    double GetTextDuration(string text);
    object GetPhonemes(string text);
    // VTable slot preservation only; never invoked (wav generation forbidden).
    bool OutputWaveToFile(string text, string path);
}
