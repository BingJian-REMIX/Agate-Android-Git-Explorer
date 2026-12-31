package com.agate.bridge;

import android.os.IBinder;
import android.os.ParcelFileDescriptor;

import java.io.ByteArrayOutputStream;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

import moe.shizuku.server.IRemoteProcess;
import moe.shizuku.server.IShizukuService;
import rikka.shizuku.Shizuku;
import rikka.shizuku.ShizukuBinderWrapper;

/**
 * C# 侧通过 JNI 调用的静态门面。
 *
 * Android 11+ 对 Android/data、Android/obb 做了系统级封锁，普通应用即使拿到
 * 「所有文件访问」也进不去。Shizuku 通过 adb/root 启动的常驻服务提供 shell 身份，
 * 这里用 IShizukuService.newProcess 起子进程执行命令，绕开该限制。
 *
 * 所有方法都返回字符串或整数，不抛异常到 C#，避免 JNI 层崩溃。
 */
public final class ShizukuShell {

    public static final int STATE_UNAVAILABLE = 0;   // 没装 Shizuku，或服务没启动
    public static final int STATE_NO_PERMISSION = 1; // 装了但本应用未授权
    public static final int STATE_READY = 2;         // 可用

    private static volatile int lastPermissionResult = Integer.MIN_VALUE;
    private static volatile boolean listenerAdded = false;
    private static final Map<String, ShellSession> sessions = new ConcurrentHashMap<>();
    private static int sessionSeq = 0;

    private ShizukuShell() {
    }

    /** 当前可用状态，见 STATE_*。 */
    public static int state() {
        try {
            if (!Shizuku.pingBinder()) return STATE_UNAVAILABLE;
            if (Shizuku.isPreV11()) return STATE_NO_PERMISSION;
            return Shizuku.checkSelfPermission() == 0 ? STATE_READY : STATE_NO_PERMISSION;
        } catch (Throwable t) {
            return STATE_UNAVAILABLE;
        }
    }

    /** Shizuku 服务版本号，未连接时为 -1。 */
    public static int version() {
        try {
            return Shizuku.getVersion();
        } catch (Throwable t) {
            return -1;
        }
    }

    /** 执行命令的 uid（通常 2000 即 shell），不可用时 -1。 */
    public static int shellUid() {
        try {
            if (!Shizuku.pingBinder()) return -1;
            return Shizuku.getUid();
        } catch (Throwable t) {
            return -1;
        }
    }

    /** 发起授权请求；结果异步写进 lastPermissionResult。 */
    public static void requestPermission(int requestCode) {
        try {
            ensureListener();
            Shizuku.requestPermission(requestCode);
        } catch (Throwable t) {
            lastPermissionResult = -1;
        }
    }

    /** 最近一次授权结果：0=允许，-1=拒绝，Integer.MIN_VALUE=还没结果。 */
    public static int lastPermissionResult() {
        return lastPermissionResult;
    }

    public static void resetPermissionResult() {
        lastPermissionResult = Integer.MIN_VALUE;
    }

    private static synchronized void ensureListener() {
        if (listenerAdded) return;
        listenerAdded = true;
        Shizuku.addRequestPermissionResultListener(new Shizuku.OnRequestPermissionResultListener() {
            @Override
            public void onRequestPermissionResult(int requestCode, int grantResult) {
                lastPermissionResult = grantResult;
            }
        });
    }

    private static IShizukuService service() throws Exception {
        IBinder binder = Shizuku.getBinder();
        if (binder == null) throw new IllegalStateException("Shizuku binder is null");
        return IShizukuService.Stub.asInterface(new ShizukuBinderWrapper(binder));
    }

    /**
     * 执行一条 sh 命令，返回 "退出码\n标准输出"。
     * 退出码为 -1 表示根本没跑起来，第二行是异常描述。
     */
    public static String exec(String command) {
        IRemoteProcess process = null;
        try {
            IShizukuService svc = service();
            process = svc.newProcess(new String[]{"sh", "-c", command}, null, "/");
            byte[] out = readAll(process.getInputStream());
            int code = process.waitFor();
            return code + "\n" + new String(out, "UTF-8");
        } catch (Throwable t) {
            return "-1\n" + t.getClass().getSimpleName() + ": " + t.getMessage();
        } finally {
            if (process != null) {
                try {
                    process.destroy();
                } catch (Throwable ignored) {
                }
            }
        }
    }

    /**
     * 启动一个常驻 sh 会话（供多实例控制台用），返回会话 id；失败返回 "ERR\n原因"。
     * 进程以 shell 身份运行，cwd 与环境变量在会话内持续保持。
     */
    public static String spawn(String cwd) {
        try {
            IShizukuService svc = service();
            String workdir = (cwd == null || cwd.isEmpty()) ? "/" : cwd;
            IRemoteProcess proc = svc.newProcess(new String[]{"sh"}, null, workdir);
            ParcelFileDescriptor outPfd = proc.getInputStream();
            ParcelFileDescriptor errPfd = proc.getErrorStream();
            ParcelFileDescriptor inPfd = proc.getOutputStream();
            String id = String.valueOf(++sessionSeq);
            ShellSession session = new ShellSession(id, proc,
                    new FileInputStream(outPfd.getFileDescriptor()),
                    new FileInputStream(errPfd.getFileDescriptor()),
                    new FileOutputStream(inPfd.getFileDescriptor()),
                    outPfd, errPfd, inPfd);
            sessions.put(id, session);
            session.start();
            return id;
        } catch (Throwable t) {
            return "ERR\n" + t.getClass().getSimpleName() + ": " + t.getMessage();
        }
    }

    /** 向常驻会话写入输入（含末尾换行）。返回 "退出码\n说明"。 */
    public static String write(String sessionId, String text) {
        ShellSession s = sessions.get(sessionId);
        if (s == null || !s.isAlive()) return "1\n会话已结束";
        try {
            s.stdin.write(text.getBytes("UTF-8"));
            s.stdin.flush();
            return "0\n";
        } catch (Throwable t) {
            return "1\n" + t.getClass().getSimpleName() + ": " + t.getMessage();
        }
    }

    /** 非阻塞取出累计输出。返回 "存活(1/0)\n输出文本"。 */
    public static String read(String sessionId) {
        ShellSession s = sessions.get(sessionId);
        if (s == null) return "0\n";
        return (s.isAlive() ? "1\n" : "0\n") + s.drain();
    }

    /** 1=存活，0=已退出，-1=会话不存在。 */
    public static int alive(String sessionId) {
        ShellSession s = sessions.get(sessionId);
        return s == null ? -1 : (s.isAlive() ? 1 : 0);
    }

    public static void close(String sessionId) {
        ShellSession s = sessions.remove(sessionId);
        if (s != null) s.close();
    }

    private static final class ShellSession {
        final String id;
        final IRemoteProcess process;
        final InputStream stdout;
        final InputStream stderr;
        final OutputStream stdin;
        final ParcelFileDescriptor[] pfds;
        final ByteArrayOutputStream buffer = new ByteArrayOutputStream();
        volatile boolean alive = true;

        ShellSession(String id, IRemoteProcess process, InputStream stdout, InputStream stderr,
                     OutputStream stdin, ParcelFileDescriptor outPfd, ParcelFileDescriptor errPfd,
                     ParcelFileDescriptor inPfd) {
            this.id = id;
            this.process = process;
            this.stdout = stdout;
            this.stderr = stderr;
            this.stdin = stdin;
            this.pfds = new ParcelFileDescriptor[]{outPfd, errPfd, inPfd};
        }

        void start() {
            final java.util.concurrent.atomic.AtomicInteger readers = new java.util.concurrent.atomic.AtomicInteger(2);
            Runnable done = () -> {
                if (readers.decrementAndGet() == 0) alive = false;
            };
            Thread outReader = new Thread(() -> { readAll(stdout); done.run(); }, "agate-sh-out-" + id);
            Thread errReader = new Thread(() -> { readAll(stderr); done.run(); }, "agate-sh-err-" + id);
            outReader.setDaemon(true);
            errReader.setDaemon(true);
            outReader.start();
            errReader.start();
        }

        private void readAll(InputStream in) {
            byte[] chunk = new byte[4096];
            int n;
            try {
                while ((n = in.read(chunk)) > 0) {
                    synchronized (buffer) { buffer.write(chunk, 0, n); }
                }
            } catch (Throwable ignored) {
            }
        }

        boolean isAlive() {
            return alive;
        }

        String drain() {
            synchronized (buffer) {
                if (buffer.size() == 0) return "";
                byte[] data = buffer.toByteArray();
                buffer.reset();
                return new String(data, java.nio.charset.StandardCharsets.UTF_8);
            }
        }

        void close() {
            alive = false;
            try { process.destroy(); } catch (Throwable ignored) {}
            try { stdin.close(); } catch (Throwable ignored) {}
            try { stdout.close(); } catch (Throwable ignored) {}
            try { stderr.close(); } catch (Throwable ignored) {}
            for (ParcelFileDescriptor pfd : pfds) {
                try { pfd.close(); } catch (Throwable ignored) {}
            }
        }
    }

    /**
     * 列目录，每行 "大小|类型|绝对路径"。
     * 用 stat 而不是 ls -l，避免文件名含空格时列错位。
     */
    public static String list(String dir) {
        String q = quote(dir);
        return exec("find " + q + " -mindepth 1 -maxdepth 1 -exec stat -c '%s|%F|%n' {} +");
    }

    /** 把受限目录里的文件复制到本应用可读的位置。 */
    public static String copy(String src, String dst) {
        return exec("cp -f " + quote(src) + " " + quote(dst));
    }

    public static String remove(String path, boolean recursive) {
        return exec("rm " + (recursive ? "-rf " : "-f ") + quote(path));
    }

    public static String rename(String src, String dst) {
        return exec("mv -f " + quote(src) + " " + quote(dst));
    }

    /** 单引号包裹，内部单引号用 '\'' 断开再拼接，防止命令注入与空格截断。 */
    private static String quote(String value) {
        if (value == null) return "''";
        return "'" + value.replace("'", "'\\''") + "'";
    }

    private static byte[] readAll(ParcelFileDescriptor pfd) throws Exception {
        if (pfd == null) return new byte[0];
        ByteArrayOutputStream buffer = new ByteArrayOutputStream();
        InputStream input = new FileInputStream(pfd.getFileDescriptor());
        try {
            byte[] chunk = new byte[8192];
            int read;
            while ((read = input.read(chunk)) > 0) {
                buffer.write(chunk, 0, read);
            }
        } finally {
            try {
                input.close();
            } catch (Throwable ignored) {
            }
            try {
                pfd.close();
            } catch (Throwable ignored) {
            }
        }
        return buffer.toByteArray();
    }
}
