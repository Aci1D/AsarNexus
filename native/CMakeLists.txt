cmake_minimum_required(VERSION 3.24)
project(AsarNexusV2Native LANGUAGES C CXX ASM_MASM)

if(NOT MSVC OR NOT CMAKE_CXX_COMPILER_ARCHITECTURE_ID STREQUAL "x64")
    message(FATAL_ERROR "The V2 native targets require MSVC x64.")
endif()

set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

add_compile_definitions($<$<COMPILE_LANGUAGE:CXX>:UNICODE> $<$<COMPILE_LANGUAGE:CXX>:_UNICODE>
    $<$<COMPILE_LANGUAGE:CXX>:WIN32_LEAN_AND_MEAN> $<$<COMPILE_LANGUAGE:CXX>:NOMINMAX>)
add_compile_options($<$<COMPILE_LANGUAGE:CXX>:/W4> $<$<COMPILE_LANGUAGE:CXX>:/WX>
    $<$<COMPILE_LANGUAGE:CXX>:/Zi> $<$<COMPILE_LANGUAGE:CXX>:/guard:cf>
    $<$<COMPILE_LANGUAGE:CXX>:/utf-8>)
add_link_options(/DEBUG /guard:cf /WX)
include_directories(include)

# Vendor sources use their upstream warning level. V2-owned C++ uses /W4 /WX.
set(MINIZ_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../vendor/miniz")
add_library(miniz STATIC "${MINIZ_DIR}/miniz.c")
target_include_directories(miniz PUBLIC "${MINIZ_DIR}")
target_compile_options(miniz PRIVATE /W1 /WX /guard:cf)

add_library(NativePatchSet STATIC common/NativePatchSet.cpp)
target_include_directories(NativePatchSet PUBLIC common)

function(native_product target kind name output_dir)
    if(kind STREQUAL "DLL")
        add_library(${target} SHARED ${ARGN})
    else()
        add_executable(${target} ${ARGN})
    endif()
    set_target_properties(${target} PROPERTIES OUTPUT_NAME "AsarNexus.${name}"
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/${output_dir}")
endfunction()

native_product(Diagnostics DLL Diagnostics injector
    diagnostics/Diagnostics.cpp diagnostics/ExitDiagnostics.cpp
    diagnostics/ExceptionDiagnostics.cpp diagnostics/LifecycleDiagnostics.cpp
    diagnostics/GpuDiagnostics.cpp diagnostics/RenderDiagnostics.cpp
    diagnostics/FreeTypeRasterGuard.cpp)
target_link_libraries(Diagnostics PRIVATE NativePatchSet bcrypt windowsapp d3d12)

native_product(InjectorHost EXE InjectorHost injector
    injector/InjectorMain.cpp injector/CollectorWorker.cpp injector/PackageActivator.cpp
    injector/RemoteModuleLoader.cpp injector/RemoteCallPlmGuard.cpp)
target_link_libraries(InjectorHost PRIVATE dbghelp psapi ole32 shell32)

native_product(ShaderTools DLL ShaderTools injector shader_tools/ShaderTools.cpp)
target_link_libraries(ShaderTools PRIVATE d3d11 d3dcompiler)

native_product(TestHost EXE TestHost tests tests/TestHost.cpp)

include(forge_sources.cmake)

native_product(DsProbe DLL DsProbe bin
    ds_probe/DsProbe.cpp ds_probe/DsBootstrap.cpp ds_probe/DsStart.cpp
    ds_probe/DsLobby.cpp ds_probe/DsCrypto.cpp ds_probe/DsReport.cpp ds_probe/DsStateEvents.cpp
    ds_probe/DsProtocol.cpp ds_probe/DsPlatform.cpp ds_probe/DsSelectionObserver.cpp
    ds_probe/DsSimScriptGuard.cpp ds_probe/DsTmsStorage.cpp ds_probe/DsTmsStorageProtocol.cpp ds_probe/DsStreamBody.cpp
    ds_probe/DsVfs.cpp ds_probe/DsVfsHooks.cpp ds_probe/DsVfsRouting.cpp)
target_compile_options(DsProbe PRIVATE /EHa)
target_link_libraries(DsProbe PRIVATE ws2_32 iphlpapi)

add_library(TestHandoffThunks OBJECT tests/HandoffFixture.asm)

native_product(NativeTests EXE NativeTests tests
    tests/NativeTestsMain.cpp tests/PeAndPatchSafety.cpp tests/ProbePipeAndCampaign.cpp tests/DisplayPolicy.cpp tests/GpuRetirement.cpp
    tests/ForgeDataGuards.cpp
    tests/CoopGrants.cpp tests/StorageAndDs.cpp tests/HandoffObserver.cpp tests/LobbyTransport.cpp
    $<TARGET_OBJECTS:ForgeHandoffThunks> $<TARGET_OBJECTS:TestHandoffThunks>
    injector/RemoteCallPlmGuard.cpp
    diagnostics/GpuDiagnostics.cpp diagnostics/ExceptionDiagnostics.cpp diagnostics/RenderDiagnostics.cpp
    forge_probe/ProbePipeSession.cpp forge_probe/coop/CoopLobbyGrant.cpp
    forge_probe/coop/CoopGameSessionGrant.cpp forge_probe/coop/CoopJoinHandleGrant.cpp
    forge_probe/coop/CoopHandoffObserver.cpp forge_probe/coop/CoopLocalSubscription.cpp
    forge_probe/coop/CoopLocalLobbyTransport.cpp forge_probe/coop/CoopNativeTaskOptions.cpp
    forge_probe/coop/CoopLocalGameTransport.cpp forge_probe/coop/CoopGameConnectionHolders.cpp
    forge_probe/coop/CoopLocalPushMessage.cpp
    forge_probe/graphics/AsyncTextureUpload.cpp forge_probe/graphics/PerfOverlay.cpp
    forge_probe/graphics/GraphicsSettingsDispatch.cpp
    forge_probe/graphics/GpuDeferredRelease.cpp forge_probe/graphics/PipelineLibrary.cpp
    forge_probe/campaign/InflateAccel.cpp forge_probe/simulation/SoundTagGuard.cpp
    forge_probe/storage/TmsLocalStore.cpp ds_probe/DsSelectionObserver.cpp
    ds_probe/DsVfs.cpp ds_probe/DsVfsHooks.cpp ds_probe/DsVfsRouting.cpp ds_probe/DsTmsStorageProtocol.cpp
    ds_probe/DsPlatform.cpp ds_probe/DsStreamBody.cpp ds_probe/DsStateEvents.cpp)
target_include_directories(NativeTests PRIVATE ds_probe forge_probe forge_probe/campaign forge_probe/coop
    forge_probe/graphics forge_probe/simulation forge_probe/storage injector diagnostics)
target_link_libraries(NativeTests PRIVATE NativePatchSet miniz ole32 bcrypt windowsapp d3d12 shell32)
add_dependencies(NativeTests ForgeProbe DsProbe InjectorHost Diagnostics ShaderTools TestHost)
