package boom.connection;

import java.io.FileInputStream;
import java.util.concurrent.CountDownLatch;
import javax.net.ssl.SSLContext;

/** Desktop smoke-test entry point. Android calls NativeTlsBridge directly. */
public final class BridgeMain {
    public static void main(String[] args) throws Exception {
        if (args.length != 4)
            throw new IllegalArgumentException("remoteHost remoteTlsPort localPort ca.pem|system");
        SSLContext context;
        if (args[3].equals("system")) context = NativeTlsBridge.platformTrust();
        else try (FileInputStream input = new FileInputStream(args[3])) {
            context = NativeTlsBridge.privateCaTrust(input);
        }
        final NativeTlsBridge bridge = new NativeTlsBridge(args[0], Integer.parseInt(args[1]), context,
            new NativeTlsBridge.Events() {
                public void tlsReady(String protocol) { System.out.println("TLS_READY " + protocol); }
                public void failed(Exception e) { System.err.println("TLS_FAILED " + e.getClass().getSimpleName()); }
            });
        bridge.start(Integer.parseInt(args[2]));
        Runtime.getRuntime().addShutdownHook(new Thread(new Runnable() {
            public void run() { bridge.close(); }
        }));
        System.out.println("LISTENING 127.0.0.1:" + args[2]);
        new CountDownLatch(1).await();
    }
}
