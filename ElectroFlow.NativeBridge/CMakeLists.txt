cmake_minimum_required(VERSION 3.20)
project(ElectroFlow.NativeBridge LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

file(GLOB_RECURSE NATIVE_SOURCES CONFIGURE_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/src/*.cpp")

add_library(ElectroFlow.NativeBridge SHARED ${NATIVE_SOURCES})
target_include_directories(ElectroFlow.NativeBridge PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_compile_definitions(ElectroFlow.NativeBridge PRIVATE ELECTROFLOW_NATIVE_EXPORTS)
