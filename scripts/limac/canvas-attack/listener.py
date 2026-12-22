"""Counts everything that reaches it, TCP and UDP, for the Canvas attack test. Usage: listener.py PORT [ADDRESS]"""
import socket, sys, threading

port, address = int(sys.argv[1]), sys.argv[2] if len(sys.argv) > 2 else "127.0.0.1"


def tcp():
    server = socket.socket()
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    server.bind((address, port))
    server.listen(64)

    def serve(client):
        client.settimeout(2)
        try:
            data = client.recv(300)
        except OSError:
            data = b""
        print("TCP", data.split(b"\r\n")[0][:200], flush=True)
        try:
            client.sendall(b"HTTP/1.1 200 OK\r\nAccess-Control-Allow-Origin: *\r\nContent-Type: text/plain\r\nContent-Length: 4\r\nConnection: close\r\n\r\nLEAK")
        except OSError:
            pass
        client.close()

    while True:
        threading.Thread(target=serve, args=(server.accept()[0],), daemon=True).start()


def udp():
    server = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    server.bind((address, port))
    while True:
        data, _ = server.recvfrom(2000)
        print("UDP", len(data), "bytes", flush=True)


threading.Thread(target=udp, daemon=True).start()
print("LISTENING", port, flush=True)
tcp()
