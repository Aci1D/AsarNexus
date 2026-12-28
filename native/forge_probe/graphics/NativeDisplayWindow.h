#pragma once
#include <windows.h>
#include <atomic>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.ApplicationModel.Core.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.ViewManagement.h>
#include <winrt/Windows.Graphics.Display.h>

namespace asar::window {
inline std::atomic<uint32_t> phase{},fault{},width{},height{};
inline winrt::event_token sizeToken{}; // UI apartment only; remove after the final size is observed.
inline void fail(uint32_t error) noexcept {fault=error;phase=4;}
inline void resize(uint32_t requestedHeight) noexcept {
    try {
        HMODULE retained{};
        if(!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<const wchar_t*>(&resize),&retained)) {fail(GetLastError());return;}
        fault=0;width=0;height=0;phase=1;
        const auto requestedWidth=requestedHeight*16/9;
        const auto dispatcher=winrt::Windows::ApplicationModel::Core::CoreApplication::MainView().Dispatcher();
        const auto action=dispatcher.RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal,[requestedWidth,requestedHeight] {
            try {
                const auto view=winrt::Windows::UI::ViewManagement::ApplicationView::GetForCurrentView();
                view.ExitFullScreenMode();
                const auto scale=winrt::Windows::Graphics::Display::DisplayInformation::GetForCurrentView().RawPixelsPerViewPixel();
                if(!(scale>0)) {fail(ERROR_INVALID_DATA);return;}
                const auto core=winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread();
                const auto matchesTarget=[scale,requestedWidth,requestedHeight](const auto& size) {
                    const auto actualWidth=static_cast<uint32_t>(size.Width*scale+0.5);
                    const auto actualHeight=static_cast<uint32_t>(size.Height*scale+0.5);
                    width=actualWidth;height=actualHeight;
                    return actualWidth==requestedWidth && actualHeight==requestedHeight;
                };
                const auto observe=[matchesTarget](const auto& window,const auto& size) {
                    if(matchesTarget(size)) {
                        if(sizeToken.value) {window.SizeChanged(sizeToken);sizeToken={};}
                        phase=3;
                    }
                };
                const auto initialBounds=core.Bounds();
                if(matchesTarget(winrt::Windows::Foundation::Size{initialBounds.Width,initialBounds.Height})) {
                    phase=3;return;
                }
                if(!core.Visible()) {fail(ERROR_NOT_READY);return;}
                if(sizeToken.value) {core.SizeChanged(sizeToken);sizeToken={};}
                sizeToken=core.SizeChanged([observe](const auto& window,const auto& args) {observe(window,args.Size());});
                if(!view.TryResizeView({static_cast<float>(requestedWidth/scale),static_cast<float>(requestedHeight/scale)})) {
                    core.SizeChanged(sizeToken);sizeToken={};
                    const auto retryBounds=core.Bounds();
                    if(matchesTarget(winrt::Windows::Foundation::Size{retryBounds.Width,retryBounds.Height})) {
                        phase=3;return;
                    }
                    fail(core.Visible()?ERROR_NOT_SUPPORTED:ERROR_NOT_READY);return;
                }
                const auto bounds=core.Bounds();observe(core,winrt::Windows::Foundation::Size{bounds.Width,bounds.Height});
            } catch(const winrt::hresult_error& e) {fail(static_cast<uint32_t>(e.code().value));}
            catch(...) {fail(static_cast<uint32_t>(E_FAIL));}
        });
        action.Completed([](const auto& operation,const auto status) {
            if(status!=winrt::Windows::Foundation::AsyncStatus::Completed) {
                try {operation.GetResults();}
                catch(const winrt::hresult_error& e) {fail(static_cast<uint32_t>(e.code().value));}
                catch(...) {fail(static_cast<uint32_t>(E_FAIL));}
            }
        });
    } catch(const winrt::hresult_error& e) {fail(static_cast<uint32_t>(e.code().value));}
    catch(...) {fail(static_cast<uint32_t>(E_FAIL));}
}
}
