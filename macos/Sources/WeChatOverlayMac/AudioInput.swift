import CoreAudio
import Foundation

struct AudioInput: Equatable {
    let id: AudioDeviceID
    let name: String
}

enum SystemAudio {
    enum Failure: LocalizedError {
        case status(OSStatus)
        case deviceUnavailable
        case didNotApply

        var errorDescription: String? {
            switch self {
            case .status(let status):
                return "Core Audio 无法更改系统默认输入（\(status)）。"
            case .deviceUnavailable:
                return "此设备已断开或无法用作系统默认输入。"
            case .didNotApply:
                return "重新读取后，系统默认输入尚未切换。"
            }
        }
    }

    static var system: AudioObjectID { AudioObjectID(kAudioObjectSystemObject) }

    static func address(
        _ selector: AudioObjectPropertySelector,
        scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal
    ) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope,
                                   mElement: kAudioObjectPropertyElementMaster)
    }

    static func currentInput() -> AudioDeviceID? {
        var device = AudioDeviceID(kAudioObjectUnknown)
        var property = address(kAudioHardwarePropertyDefaultInputDevice)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(system, &property, 0, nil, &size, &device) == noErr,
              device != kAudioObjectUnknown else { return nil }
        return device
    }

    static func inputs() -> [AudioInput] {
        var property = address(kAudioHardwarePropertyDevices)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &property, 0, nil, &size) == noErr else {
            return []
        }
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
        guard !ids.isEmpty else { return [] }
        let result = ids.withUnsafeMutableBufferPointer { buffer in
            AudioObjectGetPropertyData(system, &property, 0, nil, &size, buffer.baseAddress!)
        }
        guard result == noErr else { return [] }
        return ids.prefix(Int(size) / MemoryLayout<AudioDeviceID>.size).compactMap { device in
            guard let name = name(device), canBeDefaultInput(device) else { return nil }
            return AudioInput(id: device, name: name)
        }.sorted { lhs, rhs in
            let order = lhs.name.localizedStandardCompare(rhs.name)
            return order == .orderedSame ? lhs.id < rhs.id : order == .orderedAscending
        }
    }

    private static func name(_ device: AudioDeviceID) -> String? {
        var property = address(kAudioObjectPropertyName)
        var name: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(device, &property, 0, nil, &size, &name) == noErr else {
            return nil
        }
        guard let name = name?.takeRetainedValue() else { return nil }
        return name as String
    }

    private static func canBeDefaultInput(_ device: AudioDeviceID) -> Bool {
        var property = address(kAudioDevicePropertyDeviceCanBeDefaultDevice, scope: kAudioDevicePropertyScopeInput)
        var value: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        return AudioObjectGetPropertyData(device, &property, 0, nil, &size, &value) == noErr && value != 0
    }

    static func setDefaultInput(_ input: AudioInput) throws {
        guard canBeDefaultInput(input.id) else { throw Failure.deviceUnavailable }
        if currentInput() == input.id { return }
        var property = address(kAudioHardwarePropertyDefaultInputDevice)
        var device = input.id
        let status = AudioObjectSetPropertyData(system, &property, 0, nil,
                                                 UInt32(MemoryLayout<AudioDeviceID>.size), &device)
        guard status == noErr else { throw Failure.status(status) }
        guard currentInput() == input.id else { throw Failure.didNotApply }
    }
}
