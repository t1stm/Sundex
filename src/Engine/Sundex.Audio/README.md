# Sundex.Audio

Audio output for Sundex apps through [miniaudio](https://github.com/mackron/miniaudio), on desktop and in the browser through Web Audio. It doesn't depend on the rest of Sundex.

```sh
dotnet add package Sundex.Audio --prerelease
```

The build compiles the native audio library on Linux and macOS. See [BUILDING.md](../../../BUILDING.md) for Windows.

- `AudioDevice` lists the outputs, opens one, updates the 3D listener and shared reverb, and creates mixing buses. With no output, it returns a silent device that keeps time.
- `AudioBus` groups voices with per-bus gain, low-pass filtering, and a shared reverb send.
- `AudioBuffer` holds samples that any number of 2D or 3D `AudioVoice`s play. `AudioStream` plays frames the app feeds it.
- `AudioTypes.cs` holds 3D listener, attenuation, reverb preset, and in-memory `AudioLoader` decoding types.
- `Native/` holds the `sundex_audio` shim, built with miniaudio from `deps/` by `build/audio-native.sh`.
- A browser app links `$(SundexBrowserAudioSource)` as a `NativeFileReference`. The package sets it to the shim's source.
