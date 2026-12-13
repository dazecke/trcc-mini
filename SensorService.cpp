#define WIN32_LEAN_AND_MEAN
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <winioctl.h>
#include <sddl.h>
#include <wbemidl.h>
#include <oleauto.h>
#include <cfgmgr32.h>
#include <emi.h>
#include <cstring>
#include <cwchar>

namespace {
constexpr wchar_t ServiceName[] = L"TRCCMiniSensor";
constexpr wchar_t PipeName[] = L"\\\\.\\pipe\\TRCCMini.Sensor.v1";
constexpr wchar_t SensorClass[] = L"GSA1_ACPIMethod";
constexpr wchar_t SensorMethod[] = L"ZFCGetCurrentTemp";
constexpr wchar_t SensorGuid[] = L"{DEADBEEF-2001-0000-00A0-C90629100000}";
constexpr DWORD SensorMethodId = 293;
enum : BYTE { Supported, Unsupported, Unavailable };

struct Handle {
    HANDLE value;
    explicit Handle(HANDLE handle = nullptr) : value(handle) {}
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&) = delete;
    bool valid() const { return value && value != INVALID_HANDLE_VALUE; }
};

template<class T> struct Com {
    T* value = nullptr;
    ~Com() { reset(); }
    void reset() { if (value) { value->Release(); value = nullptr; } }
    T** out() { reset(); return &value; }
    T* operator->() const { return value; }
    Com() = default;
    Com(const Com&) = delete;
};

struct Bstr {
    BSTR value;
    explicit Bstr(const wchar_t* text = nullptr) : value(SysAllocString(text)) {}
    ~Bstr() { SysFreeString(value); }
    Bstr(const Bstr&) = delete;
};

struct Variant {
    VARIANT value;
    Variant() { VariantInit(&value); }
    ~Variant() { VariantClear(&value); }
};

SERVICE_STATUS_HANDLE statusHandle;
HANDLE stopping;

void Status(DWORD state, DWORD error = NO_ERROR, DWORD hint = 0)
{
    SERVICE_STATUS status{};
    status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    status.dwCurrentState = state;
    status.dwControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0;
    status.dwWin32ExitCode = error;
    status.dwWaitHint = hint;
    status.dwCheckPoint = hint ? 1 : 0;
    SetServiceStatus(statusHandle, &status);
}

DWORD WINAPI Control(DWORD command, DWORD, LPVOID, LPVOID)
{
    if (command == SERVICE_CONTROL_STOP || command == SERVICE_CONTROL_SHUTDOWN) {
        Status(SERVICE_STOP_PENDING, NO_ERROR, 5000);
        SetEvent(stopping);
        return NO_ERROR;
    }
    return ERROR_CALL_NOT_IMPLEMENTED;
}

bool IsBoardValue(const wchar_t* field, const wchar_t* expected)
{
    wchar_t value[128]{};
    DWORD size = sizeof(value);
    return RegGetValueW(HKEY_LOCAL_MACHINE, L"HARDWARE\\DESCRIPTION\\System\\BIOS", field,
                        RRF_RT_REG_SZ, nullptr, value, &size) == ERROR_SUCCESS
        && CompareStringOrdinal(value, -1, expected, -1, TRUE) == CSTR_EQUAL;
}

bool SupportedBoard()
{
    return IsBoardValue(L"BaseBoardManufacturer", L"Gigabyte Technology Co., Ltd.") &&
           IsBoardValue(L"BaseBoardProduct", L"B550M X AORUS ELITE WIFI7");
}

BYTE ConnectionResult(HRESULT result)
{
    switch (static_cast<ULONG>(result)) {
        case WBEM_E_INVALID_CLASS: case WBEM_E_NOT_FOUND:
        case WBEM_E_INVALID_NAMESPACE: case WBEM_E_INVALID_METHOD: return Unsupported;
        default: return Unavailable;
    }
}

class Sensors {
    Com<IWbemServices> wmi;
    Com<IWbemClassObject> parameters;
    Bstr method;
    VARIANT path{};
    ULONGLONG retryAfter = 0;
    ULONGLONG sampled[6]{};
    BYTE values[6]{};
    BYTE valid = 0, readiness = Unavailable;
    const bool board = SupportedBoard();

    HRESULT Connect()
    {
        Com<IWbemLocator> locator;
        HRESULT hr = CoCreateInstance(CLSID_WbemLocator, nullptr, CLSCTX_INPROC_SERVER,
                                      IID_IWbemLocator, reinterpret_cast<void**>(locator.out()));
        if (FAILED(hr)) return hr;
        Bstr namespc(L"ROOT\\WMI"), klass(SensorClass);
        if (!method.value) method.value = SysAllocString(SensorMethod);
        if (!namespc.value || !klass.value || !method.value) return E_OUTOFMEMORY;
        hr = locator->ConnectServer(namespc.value, nullptr, nullptr, nullptr, WBEM_FLAG_CONNECT_USE_MAX_WAIT,
                                    nullptr, nullptr, wmi.out());
        if (FAILED(hr)) return hr;
        hr = CoSetProxyBlanket(wmi.value, RPC_C_AUTHN_WINNT, RPC_C_AUTHZ_NONE, nullptr,
                               RPC_C_AUTHN_LEVEL_CALL, RPC_C_IMP_LEVEL_IMPERSONATE, nullptr, EOAC_NONE);
        if (FAILED(hr)) return hr;

        Com<IWbemClassObject> schema, input, output;
        hr = wmi->GetObject(klass.value, 0, nullptr, schema.out(), nullptr);
        if (FAILED(hr)) return hr;

        Com<IWbemQualifierSet> qualifiers;
        Variant qualifier;
        if (FAILED(schema->GetQualifierSet(qualifiers.out())) ||
            FAILED(qualifiers->Get(L"guid", 0, &qualifier.value, nullptr))) return WBEM_E_INVALID_CLASS;
        const VARIANT& guid = qualifier.value;
        if (guid.vt != VT_BSTR || !guid.bstrVal ||
            (CompareStringOrdinal(guid.bstrVal, -1, SensorGuid, -1, TRUE) != CSTR_EQUAL &&
             CompareStringOrdinal(guid.bstrVal, -1, SensorGuid + 1, 36, TRUE) != CSTR_EQUAL))
            return WBEM_E_INVALID_CLASS;
        Variant id;
        if (FAILED(schema->GetMethodQualifierSet(SensorMethod, qualifiers.out())) ||
            FAILED(qualifiers->Get(L"WmiMethodId", 0, &id.value, nullptr)) ||
            (id.value.vt != VT_I4 && id.value.vt != VT_UI4) || id.value.ulVal != SensorMethodId)
            return WBEM_E_INVALID_METHOD;

        hr = schema->GetMethod(SensorMethod, 0, input.out(), output.out());
        if (FAILED(hr)) return hr;
        CIMTYPE inputType = 0, outputType = 0;
        if (!input.value || !output.value ||
            FAILED(input->Get(L"id", 0, nullptr, &inputType, nullptr)) ||
            FAILED(output->Get(L"value", 0, nullptr, &outputType, nullptr)) ||
            inputType != CIM_UINT8 || outputType != CIM_UINT8)
            return WBEM_E_INVALID_METHOD;
        hr = input->SpawnInstance(0, parameters.out());
        if (FAILED(hr)) return hr;

        Com<IEnumWbemClassObject> instances;
        hr = wmi->CreateInstanceEnum(klass.value, WBEM_FLAG_RETURN_IMMEDIATELY | WBEM_FLAG_FORWARD_ONLY,
                                    nullptr, instances.out());
        if (FAILED(hr)) return hr;
        Com<IWbemClassObject> instance;
        ULONG count = 0;
        hr = instances->Next(1000, 1, instance.out(), &count);
        if (FAILED(hr)) return hr;
        if (!count) return hr == WBEM_S_TIMEDOUT ? E_PENDING : WBEM_E_NOT_FOUND;
        Variant instancePath;
        hr = instance->Get(L"__PATH", 0, &instancePath.value, nullptr, nullptr);
        if (FAILED(hr)) return hr;
        if (instancePath.value.vt != VT_BSTR || !instancePath.value.bstrVal) return WBEM_E_INVALID_CLASS;
        path = instancePath.value;
        VariantInit(&instancePath.value);
        return S_OK;
    }

    bool Read(BYTE index, BYTE& value)
    {
        Variant id;
        id.value.vt = VT_UI1;
        id.value.bVal = index;
        if (FAILED(parameters->Put(L"id", 0, &id.value, CIM_UINT8))) return false;
        Com<IWbemCallResult> call;
        if (FAILED(wmi->ExecMethod(path.bstrVal, method.value, WBEM_FLAG_RETURN_IMMEDIATELY,
                                   nullptr, parameters.value, nullptr, call.out())) || !call.value) return false;
        Com<IWbemClassObject> output;
        if (call->GetResultObject(450, output.out()) != S_OK || !output.value) return false;
        Variant reading;
        CIMTYPE type = 0;
        if (FAILED(output->Get(L"value", 0, &reading.value, &type, nullptr)) || type != CIM_UINT8) return false;
        if (reading.value.vt == VT_UI1) value = reading.value.bVal;
        else if (reading.value.vt == VT_I4 && reading.value.lVal >= 0 && reading.value.lVal <= 255)
            value = static_cast<BYTE>(reading.value.lVal);
        else return false;
        return true;
    }

public:
    ~Sensors() { VariantClear(&path); }

    void Respond(BYTE mask, BYTE (&reply)[11])
    {
        if (!board) { reply[3] = Unsupported; return; }
        auto now = GetTickCount64();
        if (!parameters.value && readiness != Unsupported && now >= retryAfter) {
            const HRESULT hr = Connect();
            readiness = SUCCEEDED(hr) ? Supported : ConnectionResult(hr);
            if (FAILED(hr)) {
                parameters.reset(); wmi.reset();
                retryAfter = GetTickCount64() + 5000;
            }
        }
        reply[3] = readiness;
        if (readiness != Supported) return;
        for (BYTE index = 0; index < 6; ++index) {
            BYTE bit = static_cast<BYTE>(1u << index);
            if (!(mask & bit) || WaitForSingleObject(stopping, 0) != WAIT_TIMEOUT) continue;
            now = GetTickCount64();
            if (!sampled[index] || now - sampled[index] >= 900) {
                BYTE value = 0;
                if (Read(index, value)) { values[index] = value; valid |= bit; }
                else valid &= static_cast<BYTE>(~bit);
                sampled[index] = GetTickCount64();
            }
            if (valid & bit) { reply[4] |= bit; reply[5 + index] = values[index]; }
        }
    }
};

bool Complete(HANDLE pipe, OVERLAPPED& work, DWORD timeout, DWORD& transferred)
{
    HANDLE events[]{stopping, work.hEvent};
    if (WaitForMultipleObjects(2, events, FALSE, timeout) == WAIT_OBJECT_0 + 1)
        return GetOverlappedResult(pipe, &work, &transferred, FALSE) != FALSE;
    CancelIoEx(pipe, &work);
    GetOverlappedResult(pipe, &work, &transferred, TRUE);
    return false;
}

class CpuPackageMeter {
    // The Windows PPM provider exposes this read-only RAPL channel on compatible AMD CPUs.
    static constexpr wchar_t PackageName[] = L"RAPL_Package0_PKG";
    const bool board = SupportedBoard();
    Handle meter, event;
    DWORD channels = 0, package = 0;
    ULONGLONG retryAfter = 0, sampledAt = 0;
    EMI_CHANNEL_MEASUREMENT_DATA previous{};
    bool valid = false;
    WORD tenths = 0;

    bool Query(HANDLE device, DWORD code, void* data, DWORD size, DWORD& returned)
    {
        OVERLAPPED io{};
        io.hEvent = event.value;
        ResetEvent(event.value);
        if (DeviceIoControl(device, code, nullptr, 0, data, size, &returned, &io)) return true;
        return GetLastError() == ERROR_IO_PENDING && Complete(device, io, 250, returned);
    }

    bool Connect()
    {
        if (meter.valid()) return true;
        auto now = GetTickCount64();
        if (!board || now < retryAfter) return false;
        retryAfter = now + 30000;
        if (!event.valid()) event.value = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!event.valid()) return false;
        ULONG count = 0;
        wchar_t paths[4096]{};
        GUID meterClass{0x45bd8344, 0x7ed6, 0x49cf, {0xa4, 0x40, 0xc2, 0x76, 0xc9, 0x33, 0xb0, 0x53}};
        if (CM_Get_Device_Interface_List_SizeW(&count, &meterClass, nullptr, 0) != CR_SUCCESS ||
            count < 2 || count > ARRAYSIZE(paths) ||
            CM_Get_Device_Interface_ListW(&meterClass, nullptr, paths, count, 0) != CR_SUCCESS)
            return false;
        constexpr wchar_t amd[] = L"\\\\?\\ACPI#AuthenticAMD_";
        for (auto path = paths; *path && WaitForSingleObject(stopping, 0) == WAIT_TIMEOUT; path += std::wcslen(path) + 1) {
            if (std::wcslen(path) < ARRAYSIZE(amd)-1 ||
                CompareStringOrdinal(path, ARRAYSIZE(amd)-1, amd, ARRAYSIZE(amd)-1, TRUE) != CSTR_EQUAL) continue;
            Handle candidate(CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                         nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr));
            if (!candidate.valid() || !SelectChannel(candidate.value)) continue;
            meter.value = candidate.value;
            candidate.value = nullptr;
            return true;
        }
        return false;
    }

    bool SelectChannel(HANDLE device)
    {
        EMI_VERSION version{};
        EMI_METADATA_SIZE size{};
        DWORD bytes = 0;
        if (!Query(device, IOCTL_EMI_GET_VERSION, &version, sizeof(version), bytes) ||
            bytes != sizeof(version) || version.EmiVersion != EMI_VERSION_V2 ||
            !Query(device, IOCTL_EMI_GET_METADATA_SIZE, &size, sizeof(size), bytes) || bytes != sizeof(size)) return false;
        BYTE data[1024]{};
        if (size.MetadataSize > sizeof(data) || size.MetadataSize < FIELD_OFFSET(EMI_METADATA_V2, Channels) ||
            !Query(device, IOCTL_EMI_GET_METADATA, data, size.MetadataSize, bytes) || bytes != size.MetadataSize) return false;
        EMI_METADATA_V2 metadata{};
        std::memcpy(&metadata, data, FIELD_OFFSET(EMI_METADATA_V2, Channels));
        if (metadata.ChannelCount == 0 || metadata.ChannelCount > 16 ||
            std::wmemcmp(metadata.HardwareOEM, L"Microsoft", ARRAYSIZE(L"Microsoft")) != 0 ||
            std::wmemcmp(metadata.HardwareModel, L"PPM", ARRAYSIZE(L"PPM")) != 0) return false;
        DWORD offset = FIELD_OFFSET(EMI_METADATA_V2, Channels);
        const DWORD header = FIELD_OFFSET(EMI_CHANNEL_V2, ChannelName);
        for (DWORD i = 0; i < metadata.ChannelCount; ++i) {
            if (offset > bytes || bytes - offset < header) return false;
            EMI_CHANNEL_V2 channel{};
            std::memcpy(&channel, data + offset, header);
            if (channel.ChannelNameSize > bytes - offset - header) return false;
            if (channel.MeasurementUnit == EmiMeasurementUnitPicowattHours &&
                channel.ChannelNameSize >= sizeof(PackageName) &&
                std::memcmp(data + offset + header, PackageName, sizeof(PackageName)) == 0) {
                channels = metadata.ChannelCount;
                package = i;
                return true;
            }
            offset += header + channel.ChannelNameSize;
        }
        return false;
    }

public:
    BYTE Read(bool measure, WORD& result)
    {
        if (!Connect()) return 0;
        if (!measure) return 1;
        const auto now = GetTickCount64();
        if (!sampledAt || now - sampledAt >= 900) {
            sampledAt = now;
            EMI_CHANNEL_MEASUREMENT_DATA data[16]{};
            const DWORD size = channels * sizeof(data[0]);
            DWORD bytes = 0;
            if (!Query(meter.value, IOCTL_EMI_GET_MEASUREMENT, data, size, bytes) || bytes != size) {
                CloseHandle(meter.value);
                meter.value = nullptr;
                sampledAt = 0;
                previous = {};
                valid = false;
                return 1;
            }
            const auto next = data[package];
            valid = false;
            if (previous.AbsoluteTime && next.AbsoluteTime > previous.AbsoluteTime &&
                next.AbsoluteTime - previous.AbsoluteTime <= 1200000000ULL && next.AbsoluteEnergy >= previous.AbsoluteEnergy) {
                const double scaled = 0.36 * static_cast<double>(next.AbsoluteEnergy - previous.AbsoluteEnergy) /
                                      static_cast<double>(next.AbsoluteTime - previous.AbsoluteTime);
                if (scaled < 65535.5) {
                    tenths = static_cast<WORD>(scaled + 0.5);
                    valid = true;
                }
            }
            previous = next;
        }
        result = tenths;
        return valid ? 2 : 1;
    }
};

DWORD Serve()
{
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    // Interactive local clients get only read/write data and required attributes, not pipe-instance creation.
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
        L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x100183;;;IU)", SDDL_REVISION_1, &descriptor, nullptr))
        return GetLastError();
    SECURITY_ATTRIBUTES permissions{sizeof(permissions), descriptor, FALSE};
    Handle pipe(CreateNamedPipeW(PipeName, PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
        1, 64, 64, 0, &permissions));
    DWORD error = pipe.valid() ? NO_ERROR : GetLastError();
    LocalFree(descriptor);
    if (error) return error;
    Handle completed(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    if (!completed.valid()) return GetLastError();

    const HRESULT initialized = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(initialized)) return ERROR_SERVICE_SPECIFIC_ERROR;
    const HRESULT secured = CoInitializeSecurity(nullptr, -1, nullptr, nullptr, RPC_C_AUTHN_LEVEL_DEFAULT,
                                                 RPC_C_IMP_LEVEL_IMPERSONATE, nullptr, EOAC_NONE, nullptr);
    if (FAILED(secured)) { CoUninitialize(); return ERROR_SERVICE_SPECIFIC_ERROR; }
    Status(SERVICE_RUNNING);
    {
        Sensors sensors;
        CpuPackageMeter package;
        ULONGLONG acceptAfter = 0;
        while (WaitForSingleObject(stopping, 0) == WAIT_TIMEOUT) {
            OVERLAPPED work{};
            work.hEvent = completed.value;
            ResetEvent(completed.value);
            DWORD bytes = 0;
            BOOL connected = ConnectNamedPipe(pipe.value, &work);
            if (!connected) {
                error = GetLastError();
                if (error == ERROR_IO_PENDING) {
                    if (!Complete(pipe.value, work, INFINITE, bytes)) break;
                } else if (error != ERROR_PIPE_CONNECTED) {
                    if (error != ERROR_NO_DATA) break;
                    DisconnectNamedPipe(pipe.value);
                    if (WaitForSingleObject(stopping, 100) != WAIT_TIMEOUT) break;
                    continue;
                }
            }

            ULONGLONG now = GetTickCount64();
            if (now < acceptAfter && WaitForSingleObject(stopping, static_cast<DWORD>(acceptAfter - now)) != WAIT_TIMEOUT)
                break;
            work = {}; work.hEvent = completed.value; ResetEvent(completed.value);
            BYTE request[4]{};
            bool read = ReadFile(pipe.value, request, sizeof(request), &bytes, &work) != FALSE;
            if (!read && GetLastError() == ERROR_IO_PENDING) read = Complete(pipe.value, work, 250, bytes);
            const bool extended = request[2] == 2;
            if (read && bytes == sizeof(request) && request[0] == 'T' && request[1] == 'G' &&
                (extended || request[2] == 1) && !(request[3] & (extended ? 0x80 : 0xc0))) {
                BYTE reply[11]{'T', 'G', request[2], Unavailable};
                if (!request[3] || (request[3] & 0x3f)) sensors.Respond(request[3] & 0x3f, reply);
                BYTE output[14]{};
                std::memcpy(output, reply, sizeof(reply));
                if (extended) {
                    WORD tenths = 0;
                    const bool wantsPower = (request[3] & 0x40) != 0;
                    if (wantsPower || !request[3]) output[11] = package.Read(wantsPower, tenths);
                    output[12] = static_cast<BYTE>(tenths);
                    output[13] = static_cast<BYTE>(tenths >> 8);
                }
                work = {}; work.hEvent = completed.value; ResetEvent(completed.value);
                if (!WriteFile(pipe.value, output, extended ? sizeof(output) : sizeof(reply), &bytes, &work) && GetLastError() == ERROR_IO_PENDING)
                    Complete(pipe.value, work, 250, bytes);
                // Let the client consume the reply. Cap a client that keeps its handle open.
                work = {}; work.hEvent = completed.value; ResetEvent(completed.value);
                BYTE unexpected;
                if (!ReadFile(pipe.value, &unexpected, 1, &bytes, &work) && GetLastError() == ERROR_IO_PENDING)
                    Complete(pipe.value, work, 100, bytes);
            }
            DisconnectNamedPipe(pipe.value);
            acceptAfter = GetTickCount64() + 100;
        }
    }
    CoUninitialize();
    return WaitForSingleObject(stopping, 0) == WAIT_OBJECT_0 ? NO_ERROR : error;
}

void WINAPI ServiceMain(DWORD, LPWSTR*)
{
    Handle stop(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    if (!stop.valid()) return;
    stopping = stop.value;
    statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, Control, nullptr);
    if (!statusHandle) return;
    Status(SERVICE_START_PENDING, NO_ERROR, 5000);
    Status(SERVICE_STOPPED, Serve());
}
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    SERVICE_TABLE_ENTRYW services[]{{const_cast<LPWSTR>(ServiceName), ServiceMain}, {nullptr, nullptr}};
    return StartServiceCtrlDispatcherW(services) ? 0 : static_cast<int>(GetLastError());
}
