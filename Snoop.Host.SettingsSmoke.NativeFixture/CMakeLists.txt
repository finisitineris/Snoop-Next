cmake_minimum_required(VERSION 3.20)
project(SnoopNativeFixture LANGUAGES C)

add_executable(SnoopNativeFixture main.c)
target_compile_definitions(SnoopNativeFixture PRIVATE UNICODE _UNICODE)
target_link_libraries(SnoopNativeFixture PRIVATE user32)
