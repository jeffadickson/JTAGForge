// Run a Cameo-JTAG script from C++17 and act on the result. Uses only the standard library.
//
//   cl /std:c++17 /EHsc examples/cpp/run_script.cpp        or        g++ -std=c++17 examples/cpp/run_script.cpp -o run_script
//   run_script examples/board_check.cameo --board copper-bench --enable-extest
//
// Set JTAGFORGE to the jtagforge program, or to jtagforge.dll, if it is not on PATH.
#define _CRT_SECURE_NO_WARNINGS  // allows getenv with Visual C++
#include <cstdio>
#include <cstdlib>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#ifdef _WIN32
#define popen _popen
#define pclose _pclose
#endif

struct ScriptResult {
    int exit_code;     // 0 when the script ran, even if a check failed
    std::string json;  // the report, or {"code":...,"message":...} when it could not run
    bool passed() const {
        return exit_code == 0 && json.find("\"allAssertionsPassed\":true") != std::string::npos;
    }
};

// Quotes one argument. Rejects characters that a command shell would still interpret inside quotes.
static std::string quote(const std::string& text) {
    if (text.find_first_of("\"%!$`\n\r") != std::string::npos || (!text.empty() && text.back() == '\\'))
        throw std::invalid_argument("unsupported character in argument: " + text);
    return '"' + text + '"';
}

ScriptResult run_script(const std::string& script, const std::vector<std::string>& options) {
    const char* configured = std::getenv("JTAGFORGE");
    const std::string program = configured ? configured : "jtagforge";
    const bool is_dll = program.size() > 4 && program.compare(program.size() - 4, 4, ".dll") == 0;

    std::string command = (is_dll ? "dotnet " : "") + quote(program) + " run " + quote(script);
    for (const auto& option : options) command += ' ' + quote(option);
    command += " --json";
#ifdef _WIN32
    command = '"' + command + '"';  // cmd.exe removes the outer pair
#endif

    FILE* pipe = popen(command.c_str(), "r");
    if (!pipe) throw std::runtime_error("could not start " + program);
    ScriptResult result{0, {}};
    char buffer[4096];
    while (const size_t count = std::fread(buffer, 1, sizeof buffer, pipe)) result.json.append(buffer, count);
    result.exit_code = pclose(pipe);
    return result;
}

int main(int argc, char** argv) {
    if (argc < 2) {
        std::cerr << "usage: run_script <script.cameo> [jtagforge options]\n";
        return 2;
    }
    try {
        const ScriptResult result = run_script(argv[1], {argv + 2, argv + argc});
        std::cout << result.json;  // parse with your JSON library for the individual checks
        std::cout << (result.passed() ? "PASS\n" : "FAIL\n");
        return result.passed() ? 0 : 1;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 2;
    }
}
