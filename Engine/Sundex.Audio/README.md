# Sundex.Audio

Audio output for Sundex apps through [miniaudio](https://github.com/mackron/miniaudio), on desktop and in the browser through Web Audio. It doesn't depend on the rest of Sundex.

```sh
dotnet add package Sundex.Audio --prerelease
```

The build compiles the native audio library on Linux and macOS. See [BUILDING.md](../../BUILDING.md) for Windows.

- `AudioDevice` opens an output. With no output, it returns a silent device that keeps time.
- `AudioBuffer` holds samples that any number of `AudioVoice`s play. `AudioStream` plays frames the app feeds it.
- `Native/` holds miniaudio and the `sundex_audio` shim, built by `build/audio-native.sh`.
- A browser app links `$(SundexBrowserAudioSource)` as a `NativeFileReference`. The package sets it to the shim's source.
