"""Single-read endpoint for the isolated site A namespace."""
import socket
import struct

with socket.socket() as listener:
    listener.bind(("10.207.50.19", 15022))
    listener.listen(1)
    listener.settimeout(45)
    print("Modbus TCP fixture ready", flush=True)
    client, _ = listener.accept()
    with client, client.makefile("rb") as frames:
        client.settimeout(5)
        header = frames.read(7)
        if len(header) != 7:
            raise ValueError("Incomplete MBAP header")
        transaction, protocol, length, unit = struct.unpack(">HHHB", header)
        if (protocol, length, unit) != (0, 6, 1):
            raise ValueError("Unexpected MBAP header")
        request = frames.read(5)
        if request != bytes.fromhex("0300000002"):
            raise ValueError("Expected FC03 for two test registers at address zero")
        client.sendall(struct.pack(">HHHBBBHH", transaction, 0, 7, 1, 3, 4, 0x1234, 0xABCD))
        print(f"Replied to FC03 transaction {transaction} with 0x1234 and 0xABCD", flush=True)

