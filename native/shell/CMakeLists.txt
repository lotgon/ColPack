cmake_minimum_required(VERSION 3.20)
project(colpack_shell CXX RC)

# The Explorer extension: Windows x64 only, the static CRT (nothing to install next to it).
if(NOT WIN32)
  message(FATAL_ERROR "colpack-shell is a Windows Explorer extension")
endif()

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_compile_definitions(UNICODE _UNICODE NOMINMAX _WIN32_WINNT=0x0A00)
add_compile_options(/W4 /WX /permissive- /utf-8 /EHsc /guard:cf)

add_library(colpack_info STATIC src/colpack_info.cpp)
target_include_directories(colpack_info PUBLIC src)

add_library(colpack_shell SHARED src/dll.cpp src/folder.cpp src/stream.cpp src/colpack_shell.def)
target_link_libraries(colpack_shell PRIVATE colpack_info shlwapi propsys shell32 ole32 oleaut32 uuid)
set_target_properties(colpack_shell PROPERTIES OUTPUT_NAME colpack-shell)
target_link_options(colpack_shell PRIVATE /guard:cf /DYNAMICBASE /NXCOMPAT)

# The program .colpack files open with: it opens the file in Explorer as a folder (src/open.cpp).
add_executable(colpack_open WIN32 src/open.cpp src/open.rc)
target_link_libraries(colpack_open PRIVATE shell32 ole32 oleaut32 propsys user32 uuid)
set_target_properties(colpack_open PROPERTIES OUTPUT_NAME colpack-open)
target_link_options(colpack_open PRIVATE /guard:cf /DYNAMICBASE /NXCOMPAT)

add_executable(colpack_shell_tests tests/tests.cpp)
target_link_libraries(colpack_shell_tests PRIVATE colpack_info shlwapi propsys shell32 ole32 oleaut32 uuid)
add_dependencies(colpack_shell_tests colpack_shell)
