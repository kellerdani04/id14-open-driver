// Plays a test tone (alternating left / right) into a render endpoint whose name contains args[1].
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
string name = args.Length > 1 ? args[1] : "VB-Audio Virtual Cable";
int secs = args.Length > 0 ? int.Parse(args[0]) : 6;
using var en = new MMDeviceEnumerator();
foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) Console.WriteLine("render: " + d.FriendlyName);
Console.WriteLine("default: " + en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName);
if (secs == 0) return;
var dev = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).First(d => d.FriendlyName.Contains(name) && !d.FriendlyName.Contains("16 Ch"));
Console.WriteLine("playing to " + dev.FriendlyName + "; default is " + en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName);
using var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 50);
var gen = new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.25, Type = SignalGeneratorType.Sin };
o.Init(gen);
o.Play();
Thread.Sleep(secs * 1000);
o.Stop();
