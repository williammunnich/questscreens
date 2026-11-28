/**
 * @file StreamServer.swift
 * A small TCP server that the headset app connects to. It speaks the "QS1" protocol described
 * at the top of AppLogic.swift: it greets a new client with the JSON settings line and the
 * AVCC codec record, then forwards every encoded frame it is given to every connected client.
 *
 * Why plain BSD sockets and not a framework: the server needs no TLS, no discovery and no
 * retries. A listening socket, a thread per client that waits for it to go away, and a send
 * loop is the whole job, and this way there is no framework API to guess at.
 *
 * Threading: the public properties are safe to read from any thread. All changes to the
 * client list happen on `stateQueue`. Each client has its own serial send queue, so the
 * encoder never waits for a network write.
 *
 * Keeping latency low (added 2026-11-27): if a headset cannot keep up (slow link, busy
 * decoder), queued frames would pile up and the picture would fall further and further
 * behind. So each client may have at most about 150 ms of video waiting to be written.
 * Past that, frames for that client are skipped until the next key frame, and the encoder is
 * asked for a key frame (onNeedKeyFrame). Skipping only up to a key frame matters: a decoder
 * that misses a normal frame shows broken pictures until the next key frame.
 *
 * Project: Quest Screens
 * @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
 *         (per-client send queues and frame skipping added by Claude (Anthropic))
 * @date Last edited 2026-11-27
 */
import Foundation
import Darwin

/** Everything that can go wrong while starting the server. */
enum StreamServerError: Error, CustomStringConvertible {
    /** The socket could not be created. */
    case socketFailed(Int32)
    /** Binding to the port failed (usually the port is already in use). */
    case bindFailed(Int32)
    /** Listening failed. */
    case listenFailed(Int32)

    /** A sentence for the window's status line. */
    var description: String {
        switch self {
        case .socketFailed(let code): return "Could not create a socket (error \(code))."
        case .bindFailed(let code): return "Could not use port \(StreamProtocol.port) (error \(code)). Is another copy running?"
        case .listenFailed(let code): return "Could not listen on port \(StreamProtocol.port) (error \(code))."
        }
    }
}

/** One connected headset: its socket, its send queue and how far behind it is. */
private final class StreamClient {
    /** The client socket. */
    let fd: Int32
    /** Serial queue that writes to this socket, so one slow headset never blocks the others. */
    let sendQueue: DispatchQueue
    /** Bytes handed to sendQueue but not yet written. Changed only on the server's stateQueue. */
    var pendingBytes = 0
    /** True while frames are being skipped until the next key frame. Changed only on stateQueue. */
    var waitingForKeyFrame = false

    /**
     - Parameter fd: the connected socket.
     */
    init(fd: Int32) {
        self.fd = fd
        self.sendQueue = DispatchQueue(label: "questscreens.client.\(fd)")
    }
}

/** Accepts headset connections and forwards messages to all of them. */
final class StreamServer {
    /** Protects `listenFD`, `running`, `clients`, `handshake` and `sentFrames`. */
    private let stateQueue = DispatchQueue(label: "questscreens.server.state")
    /** Runs the blocking accept() loop off the main thread. */
    private let acceptQueue = DispatchQueue(label: "questscreens.server.accept")
    /** The listening socket, or -1 when the server is stopped. */
    private var listenFD: Int32 = -1
    /** True between start() and stop(). */
    private var running = false
    /** One entry per connected headset. */
    private var clients: [StreamClient] = []
    /** The greeting sent to each new client: the JSON line and the codec record. */
    private var greeting = Data()
    /** The newest codec record message, so a headset that connects late still gets it. */
    private var codecMessage = Data()
    /** How many video frames have been broadcast since start(). */
    private var sentFrames: UInt64 = 0
    /** How many frames were skipped for a slow client since start() (counted once per client). */
    private var skippedFrames: UInt64 = 0
    /**
     Most bytes a client may have waiting before frames are skipped. Set in start() to about
     150 ms of video at the stream's bit rate, but never below 256 KB.
     */
    private var maxPendingBytes = 256 * 1024

    /**
     Called (from a send queue) when a client fell behind and needs a key frame to restart
     cleanly. main.swift connects it to CaptureEngine.requestKeyFrame().
     */
    var onNeedKeyFrame: (() -> Void)?

    /** How many frames have been skipped for slow clients since start(). */
    var framesSkipped: UInt64 { stateQueue.sync { skippedFrames } }

    /** Called with the new client count whenever a headset connects or disconnects. */
    var onClientsChanged: ((Int) -> Void)?

    /** How many headsets are connected right now. */
    var clientCount: Int { stateQueue.sync { clients.count } }

    /** How many video frames have been sent since start(). */
    var framesSent: UInt64 { stateQueue.sync { sentFrames } }

    /**
     Opens the port and starts accepting connections.
     - Parameter port: TCP port to listen on (see StreamProtocol.port).
     - Parameter greeting: bytes sent to every new client before any video.
     - Parameter bitrateBps: the stream's bit rate, used to size the per-client backlog limit.
     - Throws: StreamServerError when the socket cannot be opened.
     */
    func start(port: UInt16, greeting: Data, bitrateBps: Int) throws {
        // A client that vanishes must not kill the app with SIGPIPE.
        signal(SIGPIPE, SIG_IGN)

        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw StreamServerError.socketFailed(errno) }

        var one: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))

        var address = sockaddr_in()
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = port.bigEndian
        address.sin_addr = in_addr(s_addr: INADDR_ANY)

        let bindResult = withUnsafePointer(to: &address) { pointer in
            pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) { raw in
                bind(fd, raw, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bindResult == 0 else {
            let code = errno
            close(fd)
            throw StreamServerError.bindFailed(code)
        }

        guard listen(fd, 4) == 0 else {
            let code = errno
            close(fd)
            throw StreamServerError.listenFailed(code)
        }

        stateQueue.sync {
            listenFD = fd
            running = true
            clients = []
            self.greeting = greeting
            self.codecMessage = Data()
            sentFrames = 0
            skippedFrames = 0
            // 150 ms of video: enough to ride out a short hiccup, short enough to feel live.
            maxPendingBytes = max(256 * 1024, bitrateBps / 8 * 150 / 1000)
        }
        acceptQueue.async { [weak self] in self?.acceptLoop() }
    }

    /**
     Remembers the codec record so a headset that connects after the first frame still gets it.
     - Parameter message: a complete codecConfig message.
     */
    func setCodec(_ message: Data) {
        stateQueue.sync { codecMessage = message }
    }

    /** Closes the port and disconnects every headset. */
    func stop() {
        let (fd, openClients): (Int32, [StreamClient]) = stateQueue.sync {
            running = false
            let listener = listenFD
            listenFD = -1
            let all = clients
            clients = []
            return (listener, all)
        }
        if fd >= 0 {
            shutdown(fd, SHUT_RDWR)
            close(fd)
        }
        for client in openClients {
            shutdown(client.fd, SHUT_RDWR)
            close(client.fd)
        }
        notifyClients()
    }

    /**
     Queues one video message for every connected headset that is keeping up. Returns at once;
     the writes happen on each client's own queue. A client whose send fails is dropped, which
     is how a closed headset is noticed.
     - Parameter message: a full protocol message (length, kind, payload).
     - Parameter isKeyFrame: true when the frame is a key frame (a decoder can start on it).
     */
    func broadcast(_ message: Data, isKeyFrame: Bool) {
        var needKeyFrame = false
        let targets: [StreamClient] = stateQueue.sync {
            var chosen: [StreamClient] = []
            for client in clients {
                if client.waitingForKeyFrame && !isKeyFrame {
                    continue
                }
                if client.pendingBytes > maxPendingBytes {
                    // Behind: skip this frame and everything up to the next key frame.
                    if !client.waitingForKeyFrame || isKeyFrame {
                        needKeyFrame = true
                    }
                    client.waitingForKeyFrame = true
                    skippedFrames += 1
                    continue
                }
                client.waitingForKeyFrame = false
                client.pendingBytes += message.count
                chosen.append(client)
            }
            sentFrames += 1
            return chosen
        }
        if needKeyFrame { onNeedKeyFrame?() }

        for client in targets {
            client.sendQueue.async { [weak self] in
                guard let self else { return }
                let ok = self.sendAll(client.fd, message)
                self.stateQueue.sync { client.pendingBytes -= message.count }
                if !ok { self.removeClient(client.fd) }
            }
        }
    }

    /** Accepts connections until stop() closes the listening socket. */
    private func acceptLoop() {
        while true {
            let listener: Int32 = stateQueue.sync { running ? listenFD : -1 }
            guard listener >= 0 else { return }

            var clientAddress = sockaddr_in()
            var length = socklen_t(MemoryLayout<sockaddr_in>.size)
            let client = withUnsafeMutablePointer(to: &clientAddress) { pointer in
                pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) { raw in
                    accept(listener, raw, &length)
                }
            }
            if client < 0 {
                if errno == EINTR { continue }
                return
            }

            var one: Int32 = 1
            setsockopt(client, IPPROTO_TCP, TCP_NODELAY, &one, socklen_t(MemoryLayout<Int32>.size))
            setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
            // A small kernel send buffer, so a backlog shows up in pendingBytes (where frames
            // can be skipped) instead of hiding in the kernel as extra delay.
            var sendBuffer: Int32 = 256 * 1024
            setsockopt(client, SOL_SOCKET, SO_SNDBUF, &sendBuffer, socklen_t(MemoryLayout<Int32>.size))

            let hello = stateQueue.sync { greeting + codecMessage }
            _ = sendAll(client, hello)
            // A new client starts by waiting for a key frame; main.swift asks for one on connect.
            let entry = StreamClient(fd: client)
            entry.waitingForKeyFrame = true
            stateQueue.sync { clients.append(entry) }
            notifyClients()
            startDisconnectWatcher(client)
        }
    }

    /**
     Blocks on recv() in the background so a closed headset is noticed at once,
     not only when the next frame send fails.
     - Parameter fd: the client socket.
     */
    private func startDisconnectWatcher(_ fd: Int32) {
        DispatchQueue.global(qos: .utility).async { [weak self] in
            var buffer = [UInt8](repeating: 0, count: 256)
            while true {
                let count = recv(fd, &buffer, buffer.count, 0)
                if count <= 0 { break }
            }
            self?.removeClient(fd)
        }
    }

    /**
     Writes all bytes of a message to one socket.
     - Parameter fd: the client socket.
     - Parameter data: the bytes to write.
     - Returns: true when every byte was written; false when the socket is closed or broken.
     */
    private func sendAll(_ fd: Int32, _ data: Data) -> Bool {
        var sent = 0
        return data.withUnsafeBytes { raw -> Bool in
            guard let base = raw.baseAddress else { return true }
            while sent < data.count {
                let count = send(fd, base.advanced(by: sent), data.count - sent, 0)
                if count <= 0 { return false }
                sent += count
            }
            return true
        }
    }

    /**
     Forgets and closes one client. Safe to call twice for the same socket.
     - Parameter fd: the client socket.
     */
    private func removeClient(_ fd: Int32) {
        let wasConnected: Bool = stateQueue.sync {
            guard let index = clients.firstIndex(where: { $0.fd == fd }) else { return false }
            clients.remove(at: index)
            return true
        }
        guard wasConnected else { return }
        close(fd)
        notifyClients()
    }

    /** Tells the window that the client count changed. */
    private func notifyClients() {
        let count = clientCount
        onClientsChanged?(count)
    }
}
