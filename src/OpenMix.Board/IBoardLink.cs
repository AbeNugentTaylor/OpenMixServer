namespace OpenMix.Board;

/// <summary>A way to reach the board's GATT characteristics other than this PC's own Bluetooth radio, such as a
/// phone running the bridge page (<see cref="WebSocketBoardLink"/>). <see cref="DropMixBoard"/> keeps all of the
/// protocol logic (polling, reassembly, slot tracking, lights); the link only moves bytes.</summary>
public interface IBoardLink : IAsyncDisposable
{
    /// <summary>The board's name, as the bridge reported it.</summary>
    string? Name { get; }
    /// <summary>Firmware revision string, if the bridge could read it.</summary>
    string? Firmware { get; }
    bool IsConnected { get; }

    /// <summary>Write to a characteristic and wait until the board accepted it. Throws on failure.</summary>
    Task WriteAsync(Guid characteristic, byte[] data);
    /// <summary>Read a characteristic (battery level). Throws on failure.</summary>
    Task<byte[]> ReadAsync(Guid characteristic);

    /// <summary>A notification or indication from the board.</summary>
    event Action<Guid, byte[]>? Received;
    /// <summary>The link is gone (the phone disconnected, or lost the board).</summary>
    event Action? Closed;
}
