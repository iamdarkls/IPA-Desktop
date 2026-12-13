"""Small, fail-closed patch for immutable Sorvigolova/ipatool sources."""
from pathlib import Path
import hashlib
import json
import sys

REVISION = '3d36465d614bea25fbfb6eed53fa51ac0f16bf5f'
PROFILE = 'IPA-DESKTOP-AUTH-SAFETY/1'

def replace_once(text, before, after):
    if text.count(before) != 1:
        raise ValueError('Pinned source changed; patch requires review: ' + before[:80])
    return text.replace(before, after, 1)

def function_span(text, signature):
    start = text.index(signature)
    opening = text.index('{', start)
    # Used only for these reviewed pinned functions (no braces inside string literals).
    depth = 1
    end = opening + 1
    while depth:
        depth += (text[end] == '{') - (text[end] == '}')
        end += 1
    return start, opening, end

def patch_legacy_store(store):
    first = store.index('        // Transport retry: up to 3 attempts')
    last = store.index('        lastData = decode_plist(lastRes.body);',first)
    auth = '''        // Exactly one password POST per phase/Apple-directed redirect. No transport retry.
        const auto authHost = account_safety::apple_host(currentURL);
        if (authHost.empty()) throw IpaError("unsafe authentication endpoint");
        if (m_debug) debug_dump_auth_request(currentURL, headers, body);
        lastRes = m_http.post(currentURL, body, headers);
        std::cerr << "IPA_AUTH_STATUS http=" << lastRes.statusCode
                  << " host=" << authHost << " redirects=" << (attempt - 1) << "\\n";
        if (m_debug) debug_dump_auth_response(lastRes);
        if (lastRes.statusCode == 429) throw IpaError("rate limited by Apple (HTTP 429)");
        if (lastRes.statusCode != 200 && lastRes.statusCode != 302)
            throw IpaError("Apple authentication service unavailable (HTTP " + std::to_string(lastRes.statusCode) + ")");

'''
    store = store[:first] + auth + store[last:]
    store = replace_once(store, '        std::string customerMessage = dict_str(lastData, "customerMessage");\n\n        if (lastRes.statusCode == 302)', '''        std::string customerMessage = dict_str(lastData, "customerMessage");
        if (!failureType.empty() && failureType.size() <= 16 && failureType.find_first_not_of("0123456789-") == std::string::npos)
            std::cerr << "IPA_AUTH_FAILURE code=" << failureType << "\\n";

        if (lastRes.statusCode == 302)''')
    store = replace_once(store, '            currentURL   = locIt->second;', '            if (!account_safety::apple_url(locIt->second)) throw IpaError("unsafe authentication redirect");\n            currentURL   = locIt->second;')
    store = replace_once(store, '''        } else if (attempt == 1 && failureType == FAILURE_INVALID_CREDENTIALS) {
            retry = true;''', '''        } else if (failureType == FAILURE_INVALID_CREDENTIALS) {
            throw IpaError(authCode.empty() ? "invalid credentials" : "verification code rejected");''')
    return store

def patch_store_adi(store):
    # Leave upstream ADI, sync and licensing intact; guard the password POST.
    first = store.index('            // Transport retry: up to 3 sends on 5xx')
    last = store.index('            prov_log("authenticate: resending', first)
    store = store[:first] + """            const auto host = account_safety::apple_host(currentURL);
            if (host != "auth.itunes.apple.com" ||
                !currentURL.starts_with("https://auth.itunes.apple.com/auth/") ||
                currentURL.find_first_of("#\\\\\\r\\n") != std::string::npos)
                throw IpaError("unsafe authentication endpoint");
            lastRes = m_http.post(currentURL, body, headers);
            const int status = lastRes.statusCode;
            std::cerr << "IPA_AUTH_STATUS http=" << status
                      << " host=" << host << " redirects=" << (attempt - 1) << "\\n";
            if (status == 429) throw IpaError("rate limited by Apple (HTTP 429)");
            if ((status == 200 || status == 401 || status == 403) &&
                prov_handle("authenticate", lastRes, kAnonAdiDSID, guid, "")) {
                // Continue only for a device action accepted by upstream.
            } else {
                if (status != 200 && status != 301 && status != 302 && status != 307 && status != 308)
                    throw IpaError("Apple authentication service unavailable (HTTP " + std::to_string(status) + ")");
                break;
            }
""" + store[last:]
    store = replace_once(store, '        // The native endpoint may omit dsPersonId', """        if (!failureType.empty() && failureType.size() <= 16 && failureType.find_first_not_of("0123456789-") == std::string::npos)
            std::cerr << "IPA_AUTH_FAILURE code=" << failureType << "\\n";
        if (failureType == FAILURE_INVALID_CREDENTIALS)
            throw IpaError(authCode.empty() ? "invalid credentials" : "verification code rejected");

        // The native endpoint may omit dsPersonId""")
    store = replace_once(store, '    acc.passwordToken.set(  dict_str(lastData, "passwordToken"));',
                         '    if (acc.email.empty()) acc.email = email;\n'
                         '    acc.passwordToken.set(  dict_str(lastData, "passwordToken"));')
    return store


def patch_raw_ipa_cache(main, store, upstream_tag):
    for_header = '#include "path_utf8.h"'
    main = replace_once(main, for_header, '#include "raw_ipa_cache.h"\n' + for_header)
    store = replace_once(store, for_header, '#include "raw_ipa_cache.h"\n' + for_header)
    main = replace_once(main, '        cmd_download(args);', """        raw_ipa_cache::configure(get(args, "ipa-desktop-cache", ""), get(args, "ipa-desktop-cache-gib", ""));
        cmd_download(args);""")
    main = replace_once(main, '  download:             -b/--bundle-id', """  --ipa-desktop-cache   Cache original iOS archives in this local folder.
  --ipa-desktop-cache-gib   Limit in GiB (0–32; default 3).
  download:             -b/--bundle-id""")
    transfer = """    int64_t rangeStart = file_size(tmpDest);
    m_http.download(downloadURL, tmpDest, rangeStart, progress);"""
    if upstream_tag in ('1.3.4', '1.3.5', 'v1.3.8'):
        transfer = """    // Large files download over several connections; falls back to the
    // single-connection resumable path when that isn't possible.
    if (m_http.download_parallel(downloadURL, tmpDest, progress,
                                 chunkSize, (int)chunkHashes.size(), chunkVerify)) {
        parallelChunkVerified = (bool)chunkVerify;   // chunks already verified inline
    } else {
        int64_t rangeStart = file_size(tmpDest);
        m_http.download(downloadURL, tmpDest, rangeStart, progress);
    }"""
    apply = '    apply_patches(item, acc, tmpDest, dest, sinfs'
    apply += ', version);' if upstream_tag == 'v1.3.8' else ');'
    cache_miss_transfer = '\n'.join('    ' + line for line in transfer.splitlines())
    store = replace_once(store, transfer + """

    verify_and_report(tmpDest);

""" + apply + """
    fs::remove(ipt::fs_path(tmpDest));""", """    // Only an authorized, personalized App Store response can unlock reuse
    // of the original CDN bytes. Never cache or reuse a finished IPA.
    const bool licensed = std::any_of(sinfs.begin(), sinfs.end(),
        [](const Sinf& sinf) { return !sinf.data.empty(); });
    const auto cacheEntry = licensed ? raw_ipa_cache::entry(songId, md5Expected) : fs::path{};
    const auto tempPath = ipt::fs_path(tmpDest);
    const bool reused = raw_ipa_cache::restore(cacheEntry, tempPath, [&] {
        return ascii_iequals(md5_file_hex(tmpDest), md5Expected);
    });
    if (reused) {
        std::cerr << "IPA_RAW_CACHE_HIT\\n";
    } else {
        std::cerr << "IPA_RAW_CACHE_MISS\\n";
""" + cache_miss_transfer + """
        verify_and_report(tmpDest);
    }

""" + apply + """
    if (!reused) raw_ipa_cache::remember(tempPath, cacheEntry);
    fs::remove(tempPath);""")
    return main, store


def patch_download_progress(main):
    start = main.index('            // Machine-readable progress for GUI / piped output')
    end = main.index('            return;', start)
    return main[:start] + r"""            // Report received bytes even for parallel or size-unknown transfers.
            const auto now = std::chrono::steady_clock::now();
            if ((total > 0 && received >= total) || now - lastDraw >= std::chrono::milliseconds(200)) {
                lastDraw = now;
                fprintf(stderr, "PROGRESS:%lld:%lld\n", (long long)received, (long long)std::max<int64_t>(0, total));
                fflush(stderr);
            }
""" + main[end:]


def patch_account_adi(main, store, header, account_header):
    account_header = replace_once(account_header, '    std::string   fserial;', '    std::string   fserial;\n    std::string   adiProfile;')
    header = replace_once(header, '    // The ADI state (store AMD proof) lives next to the cookie file.\n'
                          '    explicit AppStore(const std::string& cookieFile = "")\n'
                          '        : m_http(cookieFile) { init_store_adi(cookieFile); }',
                          '    explicit AppStore(const std::string& cookieFile = "", const std::string& adiPath = "")\n'
                          '        : m_http(cookieFile) { init_store_adi(adiPath); }')
    header = replace_once(header, 'void init_store_adi(const std::string& cookieFile);',
                          'void init_store_adi(const std::string& adiPath);')
    start = store.index('void AppStore::init_store_adi(')
    end = store.index('    // With --debug:', start)
    store = store[:start] + """void AppStore::init_store_adi(const std::string& adiPath) {
    m_adiStatePath = adiPath;
    std::error_code ec;
    m_adiStateExisted = !adiPath.empty() && std::filesystem::exists(ipt::fs_path(adiPath), ec);

""" + store[end:]
    main = replace_once(main, '#include "aes.h"', '#include "sha2.h"\n#include "aes.h"')
    main = replace_once(main, '// Ensure ~/.ipatool/ exists', """static std::string account_adi_profile(std::string login) {
    for (auto& ch : login)
        if (ch >= 'A' && ch <= 'Z') ch += 'a' - 'A';
    std::string profile;
    constexpr char hex[] = "0123456789abcdef";
    for (const auto byte : sha2::digest(login)) {
        profile += hex[byte >> 4];
        profile += hex[byte & 15];
    }
    return profile;
}

static std::string account_adi_path(const std::string& profile) {
    if (profile.size() != 64 || profile.find_first_not_of("0123456789abcdef") != std::string::npos)
        return {};
    return CONFIG_DIR + "/adi-state-" + profile;
}

// Ensure ~/.ipatool/ exists""")
    main = replace_once(main, '    j["fserial"]             = std::string(acc.fserial);',
                         '    j["fserial"]             = std::string(acc.fserial);\n    j["adiProfile"]          = acc.adiProfile;')
    main = replace_once(main, '        acc.fserial             = j.value("fserial", "");',
                         '        acc.fserial             = j.value("fserial", "");\n'
                         '        acc.adiProfile          = j.value("adiProfile", "");\n'
                         '        if (account_adi_path(acc.adiProfile).empty() && !acc.email.empty())\n'
                         '            acc.adiProfile = account_adi_profile(acc.email);')
    # Login and 2FA use the same path. The protected session retains the profile
    # derived from the typed identifier, even if Apple returns a different alias.
    before, login = main.split('static void cmd_login(', 1)
    login, after = login.split('static void cmd_search(', 1)
    login = replace_once(login, '    AppStore store(COOKIE_FILE);',
                         '    const auto adiProfile = account_adi_profile(email);\n'
                         '    AppStore store(COOKIE_FILE, account_adi_path(adiProfile));')
    login = replace_once(login, '            Account acc = store.login(email, password, authCode);',
                         '            Account acc = store.login(email, password, authCode);\n'
                         '            acc.adiProfile = adiProfile;')
    constructor = '    AppStore store(COOKIE_FILE);'
    if after.count(constructor) != 7:
        raise ValueError('Review all account-scoped AppStore constructors')
    after = after.replace(constructor, '    AppStore store(COOKIE_FILE, account_adi_path(acc.adiProfile));')
    return before + 'static void cmd_login(' + login + 'static void cmd_search(' + after, store, header, account_header


def patch(root, pin_file=None):
    root = Path(root)
    main = (root/'main.cpp').read_text(encoding='utf-8')
    store = (root/'appstore.cpp').read_text(encoding='utf-8')
    http = (root/'http_client.cpp').read_text(encoding='utf-8')
    pins = json.loads(Path(pin_file or Path(__file__).with_name('pins.json')).read_text())
    native = 'upstream_tag' in pins
    for name, expected in pins['files'].items():
        source = root / name
        content = source.read_bytes() if name.startswith('binary_assets/') else source.read_text(encoding='utf-8').encode()
        if hashlib.sha256(content).hexdigest() != expected:
            raise ValueError('Unreviewed source: ' + name)
    start, opening, end = function_span(main, 'static bool silent_relogin(')
    main = main[:opening+1] + '\n    (void)acc; (void)passphrase;\n    return false; // Never send a saved password during a download.\n' + main[end-1:]
    main = replace_once(main, 'j["password"]            = acc.password.get();', 'j["password"]            = ""; // Session tokens only; never persist the Apple password.')
    main = replace_once(main, 'acc.password.set(     j.value("password", ""));', 'acc.password.set(""); // Ignore passwords left by older engines.')
    main = replace_once(main, 'int main(int argc, char** argv) {', 'int main(int argc, char** argv) {\n    if (argc == 2 && std::string(argv[1]) == "account-safety-info") {\n        std::cout << "' + PROFILE + '\\n"; return 0;\n    }')
    store = '#include "account_safety.h"\n#include <iostream>\n' + store
    store = replace_once(store, 'acc.password.set(       password);', 'acc.password.set(""); // Never retain the Apple password in the saved session.')
    if native:
        store = patch_store_adi(store)
        if pins['upstream_tag'] in ('1.3.2', '1.3.4', '1.3.5', 'v1.3.8'):
            store = replace_once(store, '    m_http.clear_cookies();',
                                 '    // Keep the challenge cookies while submitting the requested 2FA code.\n'
                                 '    if (authCode.empty()) m_http.clear_cookies();')
            store = replace_once(store, '" requesting silent re-login"', '" explicit sign-in required"')
            # A 401 on the regenerated-kbsync retry must stop the queue too.
            retry_handler = '            } catch (const std::exception& e) {\n                if (m_debug) fprintf(stderr, "[DEBUG] kbsync regeneration failed'
            store = replace_once(store, retry_handler,
                                 '            } catch (const PasswordTokenExpired&) {\n                throw;\n' + retry_handler)
        if pins['upstream_tag'] == 'v1.3.8':
            main = patch_download_progress(main)
            headers = (root/'appstore.h', root/'ipatool.h')
            main, store, appstore_h, account_h = patch_account_adi(
                main, store, *(source.read_text(encoding='utf-8') for source in headers))
            for source, corrected in zip(headers, (appstore_h, account_h)):
                source.write_text(corrected, encoding='utf-8', newline='\n')
            # Direct mode already exports NO_PROXY=* for curl. Skip PAC discovery too.
            http = replace_once(http,
                                '        g_proxy       = system_proxy_for_url(url);',
                                '        const char* bypass = std::getenv("no_proxy");\n'
                                '        if (!bypass || !*bypass) bypass = std::getenv("NO_PROXY");\n'
                                '        if (bypass && std::strcmp(bypass, "*") == 0) return;\n'
                                '        g_proxy       = system_proxy_for_url(url);')
            # The proxy helper can retry on a new route. Password/purchase POSTs get one send.
            http = replace_once(http,
                                '        rc = perform_with_proxy_fallback(curl);\n        if (hdrs)',
                                '        rc = method == "POST" ? curl_easy_perform(curl) : perform_with_proxy_fallback(curl);\n        if (hdrs)')
        main, store = patch_raw_ipa_cache(main, store, pins['upstream_tag'])
        (root/'raw_ipa_cache.h').write_bytes(Path(__file__).with_name('raw_ipa_cache.h').read_bytes())
    else:
        store = patch_legacy_store(store)
    # HTTP transport also retries on curl timeouts, even when AppStore itself does not.
    # No POST may be replayed after an uncertain outcome (including password/purchase POSTs).
    http = replace_once(http, 'if (!is_retryable_curl(rc) || attempt > API_MAX_RETRIES) break;',
                        'if (method == "POST" || !is_retryable_curl(rc) || attempt > API_MAX_RETRIES) break;')
    (root/'http_client.cpp').write_text(http,encoding='utf-8',newline='\n')
    (root/'main.cpp').write_text(main,encoding='utf-8',newline='\n')
    (root/'appstore.cpp').write_text(store,encoding='utf-8',newline='\n')
    (root/'account_safety.h').write_text((Path(__file__).with_name('account_safety.h')).read_text(),encoding='utf-8',newline='\n')
    (root/'account_safety_cfg_smoke.cpp').write_text(Path(__file__).with_name('cfg_smoke.cpp').read_text(),encoding='utf-8',newline='\n')
    with (root/'CMakeLists.txt').open('a',encoding='utf-8',newline='\n') as project:
        project.write("\nif(MINGW)\n  add_executable(ipa_cfg_smoke account_safety_cfg_smoke.cpp)\n  target_include_directories(ipa_cfg_smoke PRIVATE ${UNICORN_INCLUDE_DIR})\n  target_link_libraries(ipa_cfg_smoke PRIVATE ${UNICORN_LIBRARY})\n  target_link_options(ipa_cfg_smoke PRIVATE -static -static-libgcc -static-libstdc++)\nendif()\n")

if __name__ == '__main__':
    patch(*sys.argv[1:])
