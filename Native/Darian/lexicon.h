#include <algorithm>
#include <string>
#include <utility>
#include <vector>

static std::vector<std::pair<std::string, std::string>> dictionary;

// Upstream LEX1 dictionary after zlib inflation. Words and pronunciations
// each store the length of the common prefix followed by a new suffix.
static bool loadDictionary(const unsigned char* data, size_t length) {
    if (length < 12) return false;
    auto read32 = [](const unsigned char* p) {
        return uint32_t(p[0]) | uint32_t(p[1]) << 8 |
               uint32_t(p[2]) << 16 | uint32_t(p[3]) << 24;
    };
    size_t entries = read32(data), letters = read32(data + 4), phones = read32(data + 8);
    if (12ull + 4ull * entries + letters + phones > length) return false;
    const auto* wordIndex = data + 12;
    const auto* wordSuffix = wordIndex + 2 * entries;
    const auto* wordEnd = wordSuffix + letters;
    const auto* phoneIndex = wordEnd;
    const auto* phoneSuffix = phoneIndex + 2 * entries;
    const auto* phoneEnd = phoneSuffix + phones;

    std::string word, pronunciation;
    dictionary.reserve(entries);
    for (size_t i = 0; i < entries; ++i) {
        size_t wordPrefix = *wordIndex++, wordLength = *wordIndex++;
        size_t phonePrefix = *phoneIndex++, phoneLength = *phoneIndex++;
        if (wordPrefix > word.size() || phonePrefix > pronunciation.size() ||
            wordLength > size_t(wordEnd - wordSuffix) ||
            phoneLength > size_t(phoneEnd - phoneSuffix)) return false;
        word.resize(wordPrefix);
        word.append(reinterpret_cast<const char*>(wordSuffix), wordLength);
        pronunciation.resize(phonePrefix);
        pronunciation.append(reinterpret_cast<const char*>(phoneSuffix), phoneLength);
        dictionary.emplace_back(word, pronunciation);
        wordSuffix += wordLength;
        phoneSuffix += phoneLength;
    }
    return wordSuffix == wordEnd && phoneSuffix == phoneEnd;
}

const char* lex(const char* word) {
    auto entry = std::lower_bound(dictionary.begin(), dictionary.end(), word,
        [](const auto& pair, const char* key) { return pair.first.compare(key) < 0; });
    return entry != dictionary.end() && entry->first == word ? entry->second.c_str() : nullptr;
}
