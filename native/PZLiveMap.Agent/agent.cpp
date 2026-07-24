#include <jni.h>
#include <windows.h>

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iterator>
#include <string>
#include <thread>

namespace {

std::atomic_bool g_running{false};
JavaVM* g_vm = nullptr;
std::filesystem::path g_outputPath;
std::filesystem::path g_commandPath;

std::filesystem::path Utf8Path(const char* value) {
    if (value == nullptr || *value == '\0') {
        return {};
    }

    int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value, -1, nullptr, 0);
    if (length <= 0) {
        return {};
    }

    std::wstring wide(static_cast<size_t>(length), L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value, -1, wide.data(), length);
    wide.resize(static_cast<size_t>(length - 1));
    return std::filesystem::path(wide);
}

std::filesystem::path DefaultOutputPath() {
    wchar_t profile[MAX_PATH]{};
    DWORD length = GetEnvironmentVariableW(L"USERPROFILE", profile, MAX_PATH);
    if (length == 0 || length >= MAX_PATH) {
        return L"PZLiveMap_Player.json";
    }
    return std::filesystem::path(profile) / L"Zomboid" / L"Lua" / L"PZLiveMap_Player.json";
}

bool ClearJavaException(JNIEnv* env) {
    if (!env->ExceptionCheck()) {
        return false;
    }
    env->ExceptionClear();
    return true;
}

jclass FindGlobalClass(JNIEnv* env, const char* name) {
    jclass localClass = env->FindClass(name);
    if (ClearJavaException(env) || localClass == nullptr) {
        return nullptr;
    }
    jclass globalClass = static_cast<jclass>(env->NewGlobalRef(localClass));
    env->DeleteLocalRef(localClass);
    return globalClass;
}

void WritePosition(float x, float y, int z) {
    std::error_code error;
    std::filesystem::create_directories(g_outputPath.parent_path(), error);

    std::filesystem::path temporary = g_outputPath;
    temporary += L".native.tmp";
    const auto timestamp = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::system_clock::now().time_since_epoch()).count();

    {
        std::ofstream output(temporary, std::ios::binary | std::ios::trunc);
        if (!output) {
            return;
        }
        output << std::fixed << std::setprecision(3)
               << "{\"x\":" << x
               << ",\"y\":" << y
               << ",\"z\":" << z
               << ",\"timestamp\":" << timestamp << "}";
    }

    MoveFileExW(
        temporary.c_str(),
        g_outputPath.c_str(),
        MOVEFILE_REPLACE_EXISTING);
}

bool ReadJsonNumber(const std::string& json, const char* name, double& value) {
    const std::string key = std::string("\"") + name + "\"";
    const size_t keyPosition = json.find(key);
    if (keyPosition == std::string::npos) {
        return false;
    }
    const size_t colon = json.find(':', keyPosition + key.size());
    if (colon == std::string::npos) {
        return false;
    }

    char* end = nullptr;
    value = std::strtod(json.c_str() + colon + 1, &end);
    return end != json.c_str() + colon + 1 && std::isfinite(value);
}

bool TryTakeTeleportCommand(float& x, float& y, float& z) {
    std::filesystem::path processing = g_commandPath;
    processing += L".processing";
    if (!MoveFileExW(
            g_commandPath.c_str(),
            processing.c_str(),
            MOVEFILE_REPLACE_EXISTING)) {
        return false;
    }

    std::ifstream input(processing, std::ios::binary);
    const std::string json(
        (std::istreambuf_iterator<char>(input)),
        std::istreambuf_iterator<char>());
    input.close();
    DeleteFileW(processing.c_str());

    if (json.find("\"action\":\"teleport\"") == std::string::npos) {
        return false;
    }

    double commandX = 0;
    double commandY = 0;
    double commandZ = 0;
    if (!ReadJsonNumber(json, "x", commandX)
        || !ReadJsonNumber(json, "y", commandY)
        || !ReadJsonNumber(json, "z", commandZ)
        || commandX < -1000 || commandX > 100000
        || commandY < -1000 || commandY > 100000
        || commandZ < 0 || commandZ > 31) {
        return false;
    }

    x = static_cast<float>(commandX);
    y = static_cast<float>(commandY);
    z = static_cast<float>(commandZ);
    return true;
}

void CoordinateWorker() {
    JNIEnv* env = nullptr;
    if (g_vm->AttachCurrentThreadAsDaemon(reinterpret_cast<void**>(&env), nullptr) != JNI_OK) {
        g_running = false;
        return;
    }

    jclass playerClass = nullptr;
    jmethodID getInstance = nullptr;
    jmethodID getX = nullptr;
    jmethodID getY = nullptr;
    jmethodID getZFloat = nullptr;
    jmethodID getZInt = nullptr;
    jmethodID setX = nullptr;
    jmethodID setY = nullptr;
    jmethodID setZ = nullptr;
    jmethodID setLx = nullptr;
    jmethodID setLy = nullptr;
    jmethodID getVehicle = nullptr;

    jclass vehicleClass = nullptr;
    jclass transformClass = nullptr;
    jclass vector3fClass = nullptr;
    jmethodID vehicleGetX = nullptr;
    jmethodID vehicleGetY = nullptr;
    jmethodID vehicleSetX = nullptr;
    jmethodID vehicleSetY = nullptr;
    jmethodID vehicleGetWorldTransform = nullptr;
    jmethodID vehicleSetWorldTransform = nullptr;
    jmethodID transformConstructor = nullptr;
    jfieldID transformOrigin = nullptr;
    jfieldID vectorX = nullptr;
    jfieldID vectorZ = nullptr;

    while (g_running.load()) {
        if (playerClass == nullptr) {
            jclass localClass = env->FindClass("zombie/characters/IsoPlayer");
            const bool classLookupFailed = ClearJavaException(env);
            if (localClass == nullptr || classLookupFailed) {
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
                continue;
            }

            playerClass = static_cast<jclass>(env->NewGlobalRef(localClass));
            env->DeleteLocalRef(localClass);
            if (playerClass == nullptr) {
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
                continue;
            }

            getInstance = env->GetStaticMethodID(
                playerClass, "getInstance", "()Lzombie/characters/IsoPlayer;");
            const bool instanceLookupFailed = ClearJavaException(env);
            if (getInstance == nullptr || instanceLookupFailed) {
                env->DeleteGlobalRef(playerClass);
                playerClass = nullptr;
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
                continue;
            }

            getX = env->GetMethodID(playerClass, "getX", "()F");
            ClearJavaException(env);
            getY = env->GetMethodID(playerClass, "getY", "()F");
            ClearJavaException(env);
            getZFloat = env->GetMethodID(playerClass, "getZ", "()F");
            if (getZFloat == nullptr) {
                ClearJavaException(env);
                getZInt = env->GetMethodID(playerClass, "getZ", "()I");
                ClearJavaException(env);
            }
            setX = env->GetMethodID(playerClass, "setX", "(F)V");
            ClearJavaException(env);
            setY = env->GetMethodID(playerClass, "setY", "(F)V");
            ClearJavaException(env);
            setZ = env->GetMethodID(playerClass, "setZ", "(F)V");
            ClearJavaException(env);
            setLx = env->GetMethodID(playerClass, "setLx", "(F)V");
            ClearJavaException(env);
            setLy = env->GetMethodID(playerClass, "setLy", "(F)V");
            ClearJavaException(env);
            getVehicle = env->GetMethodID(
                playerClass, "getVehicle", "()Lzombie/vehicles/BaseVehicle;");
            ClearJavaException(env);

            if (getX == nullptr || getY == nullptr
                || (getZFloat == nullptr && getZInt == nullptr)
                || setX == nullptr || setY == nullptr || setZ == nullptr
                || setLx == nullptr || setLy == nullptr) {
                env->DeleteGlobalRef(playerClass);
                playerClass = nullptr;
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
                continue;
            }

            vehicleClass = FindGlobalClass(env, "zombie/vehicles/BaseVehicle");
            transformClass = FindGlobalClass(env, "zombie/core/physics/Transform");
            vector3fClass = FindGlobalClass(env, "org/joml/Vector3f");
            if (vehicleClass != nullptr && transformClass != nullptr && vector3fClass != nullptr) {
                vehicleGetX = env->GetMethodID(vehicleClass, "getX", "()F");
                ClearJavaException(env);
                vehicleGetY = env->GetMethodID(vehicleClass, "getY", "()F");
                ClearJavaException(env);
                vehicleSetX = env->GetMethodID(vehicleClass, "setX", "(F)V");
                ClearJavaException(env);
                vehicleSetY = env->GetMethodID(vehicleClass, "setY", "(F)V");
                ClearJavaException(env);
                vehicleGetWorldTransform = env->GetMethodID(
                    vehicleClass,
                    "getWorldTransform",
                    "(Lzombie/core/physics/Transform;)Lzombie/core/physics/Transform;");
                ClearJavaException(env);
                vehicleSetWorldTransform = env->GetMethodID(
                    vehicleClass,
                    "setWorldTransform",
                    "(Lzombie/core/physics/Transform;)V");
                ClearJavaException(env);
                transformConstructor = env->GetMethodID(transformClass, "<init>", "()V");
                ClearJavaException(env);
                transformOrigin = env->GetFieldID(
                    transformClass, "origin", "Lorg/joml/Vector3f;");
                ClearJavaException(env);
                vectorX = env->GetFieldID(vector3fClass, "x", "F");
                ClearJavaException(env);
                vectorZ = env->GetFieldID(vector3fClass, "z", "F");
                ClearJavaException(env);
            }
        }

        jobject player = env->CallStaticObjectMethod(playerClass, getInstance);
        if (ClearJavaException(env) || player == nullptr) {
            std::this_thread::sleep_for(std::chrono::milliseconds(200));
            continue;
        }

        float teleportX = 0;
        float teleportY = 0;
        float teleportZ = 0;
        if (TryTakeTeleportCommand(teleportX, teleportY, teleportZ)) {
            const bool vehicleTeleportReady =
                getVehicle != nullptr
                && vehicleClass != nullptr
                && transformClass != nullptr
                && vector3fClass != nullptr
                && vehicleGetX != nullptr
                && vehicleGetY != nullptr
                && vehicleSetX != nullptr
                && vehicleSetY != nullptr
                && vehicleGetWorldTransform != nullptr
                && vehicleSetWorldTransform != nullptr
                && transformConstructor != nullptr
                && transformOrigin != nullptr
                && vectorX != nullptr
                && vectorZ != nullptr;

            if (vehicleTeleportReady) {
                jobject vehicle = env->CallObjectMethod(player, getVehicle);
                const bool vehicleLookupFailed = ClearJavaException(env);
                if (!vehicleLookupFailed && vehicle != nullptr) {
                    jobject transform = env->NewObject(transformClass, transformConstructor);
                    if (transform != nullptr && !ClearJavaException(env)) {
                        jobject returnedTransform =
                            env->CallObjectMethod(vehicle, vehicleGetWorldTransform, transform);
                        const bool transformFailed = ClearJavaException(env);
                        if (!transformFailed) {
                            jobject origin = env->GetObjectField(transform, transformOrigin);
                            if (origin != nullptr && !ClearJavaException(env)) {
                                const float currentVehicleX =
                                    env->CallFloatMethod(vehicle, vehicleGetX);
                                const float currentVehicleY =
                                    env->CallFloatMethod(vehicle, vehicleGetY);
                                const float physicsX = env->GetFloatField(origin, vectorX);
                                const float physicsZ = env->GetFloatField(origin, vectorZ);
                                if (!ClearJavaException(env)) {
                                    env->SetFloatField(
                                        origin, vectorX, physicsX + teleportX - currentVehicleX);
                                    env->SetFloatField(
                                        origin, vectorZ, physicsZ + teleportY - currentVehicleY);
                                    env->CallVoidMethod(
                                        vehicle, vehicleSetWorldTransform, transform);
                                    env->CallVoidMethod(vehicle, vehicleSetX, teleportX);
                                    env->CallVoidMethod(vehicle, vehicleSetY, teleportY);
                                    ClearJavaException(env);
                                }
                                env->DeleteLocalRef(origin);
                            }
                        }
                        if (returnedTransform != nullptr) {
                            env->DeleteLocalRef(returnedTransform);
                        }
                        env->DeleteLocalRef(transform);
                    }
                    env->DeleteLocalRef(vehicle);
                }
            }

            env->CallVoidMethod(player, setLx, teleportX);
            env->CallVoidMethod(player, setLy, teleportY);
            env->CallVoidMethod(player, setX, teleportX);
            env->CallVoidMethod(player, setY, teleportY);
            env->CallVoidMethod(player, setZ, teleportZ);
            ClearJavaException(env);
        }

        const float x = env->CallFloatMethod(player, getX);
        const float y = env->CallFloatMethod(player, getY);
        const int z = getZFloat != nullptr
            ? static_cast<int>(std::lround(env->CallFloatMethod(player, getZFloat)))
            : env->CallIntMethod(player, getZInt);
        const bool failed = ClearJavaException(env);
        env->DeleteLocalRef(player);

        if (!failed && std::isfinite(x) && std::isfinite(y)) {
            WritePosition(x, y, z);
        }

        std::this_thread::sleep_for(std::chrono::milliseconds(200));
    }

    if (playerClass != nullptr) {
        env->DeleteGlobalRef(playerClass);
    }
    if (vehicleClass != nullptr) {
        env->DeleteGlobalRef(vehicleClass);
    }
    if (transformClass != nullptr) {
        env->DeleteGlobalRef(transformClass);
    }
    if (vector3fClass != nullptr) {
        env->DeleteGlobalRef(vector3fClass);
    }
    g_vm->DetachCurrentThread();
}

jint StartAgent(JavaVM* vm, char* options) {
    bool expected = false;
    if (!g_running.compare_exchange_strong(expected, true)) {
        return JNI_OK;
    }

    g_vm = vm;
    g_outputPath = Utf8Path(options);
    if (g_outputPath.empty()) {
        g_outputPath = DefaultOutputPath();
    }
    g_commandPath = g_outputPath.parent_path() / L"PZLiveMap_Command.json";

    try {
        std::thread(CoordinateWorker).detach();
    } catch (...) {
        g_running = false;
        return JNI_ERR;
    }
    return JNI_OK;
}

} // namespace

extern "C" JNIEXPORT jint JNICALL Agent_OnAttach(
    JavaVM* vm, char* options, void* reserved) {
    (void)reserved;
    return StartAgent(vm, options);
}

extern "C" JNIEXPORT jint JNICALL Agent_OnLoad(
    JavaVM* vm, char* options, void* reserved) {
    (void)reserved;
    return StartAgent(vm, options);
}

extern "C" JNIEXPORT void JNICALL Agent_OnUnload(JavaVM*) {
    g_running = false;
}
