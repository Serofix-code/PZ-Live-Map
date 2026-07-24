local OUTPUT_FILE = "PZLiveMap_Player.json"
local WRITE_INTERVAL_MS = 200
local lastWrite = 0

local function writePosition(player)
    if not player or player ~= getSpecificPlayer(0) then
        return
    end

    local now = getTimestampMs()
    if now - lastWrite < WRITE_INTERVAL_MS then
        return
    end
    lastWrite = now

    local writer = getFileWriter(OUTPUT_FILE, true, false)
    if not writer then
        return
    end

    writer:write(string.format(
        "{\"x\":%.3f,\"y\":%.3f,\"z\":%d,\"timestamp\":%d}",
        player:getX(),
        player:getY(),
        player:getZ(),
        now
    ))
    writer:close()
end

Events.OnPlayerUpdate.Add(writePosition)
print("[PZ Live Map Bridge] Coordinate bridge loaded")
