package boom.connection;

import java.io.Closeable;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.RandomAccessFile;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.security.GeneralSecurityException;
import java.security.KeyStore;
import java.security.cert.Certificate;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.nio.charset.StandardCharsets;
import java.util.Collection;
import java.util.Collections;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Semaphore;
import java.util.concurrent.ThreadFactory;
import java.util.concurrent.atomic.AtomicBoolean;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLParameters;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManagerFactory;

/** New transport code, not decompiled code. Android API 24+ or Java 8+.
 * libg uses TCP to 127.0.0.1:localPort; this class connects to a TLS endpoint.
 * The remote certificate chain AND hostname are verified before any game bytes
 * are forwarded. Pepper and the native seven-byte frame remain unchanged.
 */
public final class NativeTlsBridge implements Closeable {
    public interface Events {
        void tlsReady(String protocol);
        void failed(Exception error);
    }

    private final String remoteHost;
    private final int remotePort;
    private final SSLContext context;
    private final Events events;
    private final Semaphore slots = new Semaphore(4);
    private final Set<Session> sessions = Collections.newSetFromMap(
        new ConcurrentHashMap<Session, Boolean>());
    private final AtomicBoolean closed = new AtomicBoolean();
    private final ExecutorService workers = Executors.newCachedThreadPool(new ThreadFactory() {
        public Thread newThread(Runnable r) {
            Thread t = new Thread(r, "boom-tls-io");
            t.setDaemon(true);
            return t;
        }
    });
    private ServerSocket listener;

    public NativeTlsBridge(String remoteHost, int remotePort,
                           SSLContext context, Events events) {
        if (remoteHost == null || remoteHost.isEmpty() || context == null)
            throw new IllegalArgumentException("TLS host/context is required");
        if (remotePort < 1 || remotePort > 65535)
            throw new IllegalArgumentException("Invalid TLS port");
        this.remoteHost = remoteHost;
        this.remotePort = remotePort;
        this.context = context;
        this.events = events;
    }

    /** Call before createGameMain(), once for the lifetime of the game process.
     * Binding is synchronous: failure throws, with no plaintext fallback.
     */
    public synchronized void start(int localPort) throws IOException {
        if (closed.get() || listener != null) throw new IllegalStateException("Already started/closed");
        ServerSocket candidate = new ServerSocket();
        try {
            candidate.bind(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), localPort), 4);
            listener = candidate;
            workers.execute(new Runnable() { public void run() { acceptLoop(); } });
        } catch (IOException | RuntimeException e) {
            candidate.close();
            throw e;
        }
    }

    private void acceptLoop() {
        while (!closed.get()) {
            try {
                Socket local = listener.accept();
                if (!slots.tryAcquire()) { local.close(); continue; }
                final Session session = new Session(local);
                sessions.add(session);
                if (closed.get()) { session.close(); continue; }
                try {
                    workers.execute(new Runnable() { public void run() { connectAndRelay(session); } });
                } catch (RuntimeException e) { session.close(); throw e; }
            } catch (Exception e) {
                if (!closed.get()) report(e);
            }
        }
    }

    private void connectAndRelay(final Session session) {
        try {
            session.local.setTcpNoDelay(true);
            Socket network = new Socket();
            session.setRemote(network);
            network.connect(new InetSocketAddress(remoteHost, remotePort), 10000);
            SSLSocket tls = (SSLSocket) context.getSocketFactory()
                .createSocket(network, remoteHost, remotePort, true);
            session.setRemote(tls);
            tls.setUseClientMode(true);
            tls.setEnabledProtocols(new String[] { "TLSv1.2" });
            SSLParameters parameters = tls.getSSLParameters();
            parameters.setEndpointIdentificationAlgorithm("HTTPS");
            tls.setSSLParameters(parameters);
            tls.setSoTimeout(10000);
            tls.startHandshake();
            tls.setSoTimeout(0); // Normal gameplay may be idle; no artificial read deadline.
            tls.setTcpNoDelay(true);
            if (events != null) events.tlsReady(tls.getSession().getProtocol());
            final SSLSocket remote = tls;
            workers.execute(new Runnable() {
                public void run() { pipe(session, session.local, remote); }
            });
            pipe(session, tls, session.local);
        } catch (Exception e) {
            if (!closed.get() && !session.done.get()) report(e);
        } finally { session.close(); }
    }

    private void pipe(Session session, Socket from, Socket to) {
        try {
            InputStream input = from.getInputStream();
            OutputStream output = to.getOutputStream();
            byte[] bytes = new byte[16384];
            int count;
            while ((count = input.read(bytes)) != -1) {
                if (count > 0) output.write(bytes, 0, count);
            }
        } catch (Exception e) {
            if (!closed.get() && !session.done.get()) report(e);
        } finally { session.close(); }
    }

    private void report(Exception e) {
        if (events != null) {
            try { events.failed(e); } catch (RuntimeException ignored) { }
        }
    }

    private final class Session {
        final Socket local;
        final AtomicBoolean done = new AtomicBoolean();
        private Socket remote;
        Session(Socket local) { this.local = local; }
        synchronized void setRemote(Socket socket) throws IOException {
            if (done.get()) { socket.close(); throw new IOException("Bridge session closed"); }
            remote = socket;
        }
        synchronized void close() {
            if (!done.compareAndSet(false, true)) return;
            try { local.close(); } catch (IOException ignored) { }
            if (remote != null) try { remote.close(); } catch (IOException ignored) { }
            sessions.remove(this);
            slots.release();
        }
    }

    public synchronized void close() {
        if (!closed.compareAndSet(false, true)) return;
        if (listener != null) try { listener.close(); } catch (IOException ignored) { }
        for (Session session : sessions) session.close();
        workers.shutdownNow();
    }

    public static SSLContext platformTrust() throws GeneralSecurityException {
        SSLContext context = SSLContext.getInstance("TLS");
        context.init(null, null, null);
        return context;
    }

    /** Fail closed if the supplied 30.125 library would bypass the TLS bridge.
     * These file offsets are specific to the analyzed ARMv7 ELF. The optional
     * Android patch calls this BEFORE loading libg/createGameMain.
     */
    public static void requireLoopbackEndpoint(File library, int localPort) throws IOException {
        try (RandomAccessFile input = new RandomAccessFile(library, "r")) {
            byte[] header = new byte[20];
            input.readFully(header);
            if (header[0] != 0x7f || header[1] != 'E' || header[2] != 'L' || header[3] != 'F'
                || header[4] != 1 || header[5] != 1 || header[18] != 40 || header[19] != 0)
                throw new IOException("Unsupported native library for the TLS endpoint guard");
            if (!readSlot(input, 0x57673e, 23).equals("127.0.0.1")
                || !readSlot(input, 0x576755, 29).equals("127.0.0.1")
                || !readSlot(input, 0x576700, 5).equals(Integer.toString(localPort)))
                throw new IOException("Native endpoints must use the TLS loopback bridge");
        }
    }

    private static String readSlot(RandomAccessFile input, long offset, int length) throws IOException {
        input.seek(offset);
        byte[] slot = new byte[length];
        input.readFully(slot);
        for (int i = 0; i < length; i++)
            if (slot[i] == 0) return new String(slot, 0, i, StandardCharsets.US_ASCII);
        throw new IOException("Missing native endpoint terminator");
    }

    /** Trust ONLY the supplied private CA bundle, not arbitrary certificates.
     * Pass a PEM stream from assets for a private server; never ship its key.
     */
    public static SSLContext privateCaTrust(InputStream pem) throws GeneralSecurityException {
        Collection<? extends Certificate> certificates = CertificateFactory.getInstance("X.509")
            .generateCertificates(pem);
        if (certificates.isEmpty()) throw new GeneralSecurityException("Empty CA bundle");
        KeyStore store = KeyStore.getInstance(KeyStore.getDefaultType());
        try { store.load(null, null); }
        catch (IOException e) { throw new GeneralSecurityException(e); }
        int index = 0;
        for (Certificate certificate : certificates) {
            if (!(certificate instanceof X509Certificate)
                || ((X509Certificate) certificate).getBasicConstraints() < 0)
                throw new GeneralSecurityException("Trust bundle must contain CA certificates");
            ((X509Certificate) certificate).checkValidity();
            store.setCertificateEntry("boom-ca-" + index++, certificate);
        }
        TrustManagerFactory factory = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
        factory.init(store);
        SSLContext context = SSLContext.getInstance("TLS");
        context.init(null, factory.getTrustManagers(), null);
        return context;
    }
}
