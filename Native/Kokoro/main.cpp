#include "../VoiceWave.h"
#include "SherpaTts.h"

#include <cstdlib>
#include <cwchar>
#include <memory>

#ifdef _WIN32
#include <windows.h>
int wmain(int argc, wchar_t** argv) {
    if (argc != 3) return 2;
    auto library = LoadLibraryExW(argv[1], nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    auto symbol = [library](const char* name) { return GetProcAddress(library, name); };
    auto percent = std::wcstol(argv[2], nullptr, 10);
#else
#include <dlfcn.h>
int main(int argc, char** argv) {
    if (argc != 3) return 2;
    auto library = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    auto symbol = [library](const char* name) { return dlsym(library, name); };
    auto percent = std::strtol(argv[2], nullptr, 10);
#endif
    if (!library) {
        fputs("Could not load the Kokoro CPU runtime.\n", stderr);
        return 3;
    }

    auto create = reinterpret_cast<CreateOfflineTts>(symbol("SherpaOnnxCreateOfflineTts"));
    auto destroy = reinterpret_cast<DestroyOfflineTts>(symbol("SherpaOnnxDestroyOfflineTts"));
    auto generate = reinterpret_cast<GenerateWithConfig>(symbol("SherpaOnnxOfflineTtsGenerateWithConfig"));
    auto freeAudio = reinterpret_cast<DestroyGeneratedAudio>(symbol("SherpaOnnxDestroyOfflineTtsGeneratedAudio"));
    if (!create || !destroy || !generate || !freeAudio || percent < 50 || percent > 200) return 3;

    SetBinaryStreams();
    char text[8192] = {};
    if (fread(text, 1, sizeof text - 1, stdin) == sizeof text - 1 || ferror(stdin)) return 4;

    SherpaOnnxOfflineTtsConfig config{};
    config.model.num_threads = 2;
    config.model.provider = "cpu";
    config.model.kokoro.model = "model.int8.onnx";
    config.model.kokoro.voices = "voices.bin";
    config.model.kokoro.tokens = "tokens.txt";
    config.model.kokoro.data_dir = "espeak-ng-data";
    config.model.kokoro.lexicon = "lexicon-us-en.txt";
    config.model.kokoro.length_scale = 1.f;
    config.max_num_sentences = 1;
    config.silence_scale = .2f;
    std::unique_ptr<const SherpaOnnxOfflineTts, DestroyOfflineTts> tts(create(&config), destroy);
    if (!tts) return 4;

    SherpaOnnxGenerationConfig generation{};
    generation.speed = percent / 100.f;
    generation.silence_scale = .2f;
    generation.sid = 3;  // af_heart in the pinned Kokoro v1.0 package.
    std::unique_ptr<const SherpaOnnxGeneratedAudio, DestroyGeneratedAudio> audio(
        generate(tts.get(), text, &generation, nullptr, nullptr), freeAudio);
    if (!audio || !audio->samples || audio->n <= 0 || audio->sample_rate != 24000 || audio->n > 24000 * 120)
        return 4;
    return WriteWave(audio->samples, audio->n, audio->sample_rate) ? 0 : 5;
}
