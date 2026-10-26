package boom.connection;

import java.io.File;

/** Test entry point for the Android startup endpoint guard. */
public final class EndpointCheckMain {
    public static void main(String[] args) throws Exception {
        NativeTlsBridge.requireLoopbackEndpoint(new File(args[0]), Integer.parseInt(args[1]));
        System.out.println("ENDPOINT_VERIFIED");
    }
}
