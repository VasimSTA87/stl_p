using System;
using System.Diagnostics;
using OpenTK;
using OpenTK.Graphics;
using OpenTK.Graphics.OpenGL;
using OpenTK.Input;
using System.Drawing;

namespace STL_Graphics
{
    public static class STL_Graphics
    {
        private static GameWindow window;
        private static Stopwatch clock;
        private static long lastTick;
        private static int width;
        private static int height;
        private static bool is3DMode;
        private static double fieldOfView = 70;
        private static double nearPlane = 0.1;
        private static double farPlane = 500;
        private static double cameraX;
        private static double cameraY;
        private static double cameraZ = 4;
        private static double cameraYaw;
        private static double cameraPitch;
        private static double cameraRoll;

        public static void Create(string title, int windowWidth, int windowHeight)
        {
            if (window != null)
            {
                try
                {
                    if (!window.IsExiting)
                        window.Close();
                }
                catch
                {
                }

                try
                {
                    window.Dispose();
                }
                catch
                {
                }

                window = null;
                clock = null;
            }
            if (windowWidth <= 0 || windowHeight <= 0)
                throw new ArgumentOutOfRangeException("windowWidth", "Window dimensions must be positive.");

            width = windowWidth;
            height = windowHeight;
            is3DMode = false;
            ResetCamera();
            window = new GameWindow(width, height, GraphicsMode.Default, title ?? "STL Game2D")
            {
                ClientSize = new Size(width, height),
                WindowState = WindowState.Normal,
                Visible = true,
                VSync = VSyncMode.On
            };
            window.Closed += OnWindowClosed;
            window.Resize += OnWindowResize;
            window.ProcessEvents();
            window.Visible = true;
            clock = Stopwatch.StartNew();
            lastTick = clock.ElapsedTicks;
            Configure2D();
        }

        public static void Create3D(string title, int windowWidth, int windowHeight)
        {
            Create(title, windowWidth, windowHeight);
            is3DMode = true;
            Configure3D();
        }

        public static void PollEvents()
        {
            EnsureWindow();
            window.ProcessEvents();
        }

        public static bool ShouldClose()
        {
            return window == null || window.IsExiting;
        }

        public static double GetDeltaTime()
        {
            EnsureWindow();
            long currentTick = clock.ElapsedTicks;
            double delta = (currentTick - lastTick) / (double)Stopwatch.Frequency;
            lastTick = currentTick;
            return delta;
        }

        public static bool KeyDown(int keyCode)
        {
            EnsureWindow();
            if (keyCode < 0 || keyCode > 255)
                return false;
            return Keyboard.GetState().IsKeyDown((Key)keyCode);
        }

        public static void BeginFrame(double red, double green, double blue)
        {
            EnsureWindow();
            Configure2D();
            is3DMode = false;
            GL.ClearColor(ToColor(red), ToColor(green), ToColor(blue), 1f);
            GL.Clear(ClearBufferMask.ColorBufferBit);
        }

        public static void BeginFrame3D(double red, double green, double blue)
        {
            EnsureWindow();
            is3DMode = true;
            Configure3D();
            GL.ClearColor(ToColor(red), ToColor(green), ToColor(blue), 1f);
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            ApplyCamera();
        }

        public static void EndFrame()
        {
            EnsureWindow();
            window.SwapBuffers();
        }

        public static void DrawRectangle(double x, double y, double rectangleWidth, double rectangleHeight,
            double red, double green, double blue)
        {
            EnsureWindow();
            if (rectangleWidth < 0 || rectangleHeight < 0)
                throw new ArgumentOutOfRangeException("rectangleWidth", "Rectangle dimensions cannot be negative.");

            SetColor(red, green, blue);
            GL.Begin(PrimitiveType.Quads);
            GL.Vertex2(x, y);
            GL.Vertex2(x + rectangleWidth, y);
            GL.Vertex2(x + rectangleWidth, y + rectangleHeight);
            GL.Vertex2(x, y + rectangleHeight);
            GL.End();
        }

        public static void SetPerspective(double fovDegrees, double near, double far)
        {
            EnsureWindow();
            if (fovDegrees <= 1 || fovDegrees >= 179)
                throw new ArgumentOutOfRangeException("fovDegrees", "FOV must be in range (1, 179).");
            if (near <= 0)
                throw new ArgumentOutOfRangeException("near", "Near plane must be positive.");
            if (far <= near)
                throw new ArgumentOutOfRangeException("far", "Far plane must be greater than near plane.");

            fieldOfView = fovDegrees;
            nearPlane = near;
            farPlane = far;
            if (is3DMode)
                Configure3D();
        }

        public static void SetCamera(double x, double y, double z, double yawDegrees, double pitchDegrees, double rollDegrees)
        {
            EnsureWindow();
            cameraX = x;
            cameraY = y;
            cameraZ = z;
            cameraYaw = yawDegrees;
            cameraPitch = pitchDegrees;
            cameraRoll = rollDegrees;
        }

        public static void MoveCamera(double forward, double right, double up)
        {
            EnsureWindow();
            double yawRad = cameraYaw * Math.PI / 180.0;
            double cosYaw = Math.Cos(yawRad);
            double sinYaw = Math.Sin(yawRad);

            cameraX += sinYaw * forward + cosYaw * right;
            cameraZ += -cosYaw * forward + sinYaw * right;
            cameraY += up;
        }

        public static void DrawCube(double x, double y, double z,
            double sizeX, double sizeY, double sizeZ,
            double rotationX, double rotationY, double rotationZ,
            double red, double green, double blue)
        {
            EnsureWindow();
            if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
                throw new ArgumentOutOfRangeException("sizeX", "Cube dimensions must be positive.");

            GL.PushMatrix();
            GL.Translate(x, y, z);
            GL.Rotate(rotationX, 1, 0, 0);
            GL.Rotate(rotationY, 0, 1, 0);
            GL.Rotate(rotationZ, 0, 0, 1);
            GL.Scale(sizeX, sizeY, sizeZ);

            DrawSolidUnitCube(red, green, blue);

            GL.PopMatrix();
        }

        public static void DrawLine3D(double x1, double y1, double z1,
            double x2, double y2, double z2,
            double red, double green, double blue, double thickness)
        {
            EnsureWindow();
            if (thickness <= 0)
                throw new ArgumentOutOfRangeException("thickness", "Line thickness must be positive.");

            SetColor(red, green, blue);
            GL.LineWidth((float)thickness);
            GL.Begin(PrimitiveType.Lines);
            GL.Vertex3(x1, y1, z1);
            GL.Vertex3(x2, y2, z2);
            GL.End();
            GL.LineWidth(1f);
        }

        public static void DrawLine(double x1, double y1, double x2, double y2,
            double red, double green, double blue, double thickness)
        {
            EnsureWindow();
            if (thickness <= 0)
                throw new ArgumentOutOfRangeException("thickness", "Line thickness must be positive.");

            SetColor(red, green, blue);
            GL.LineWidth((float)thickness);
            GL.Begin(PrimitiveType.Lines);
            GL.Vertex2(x1, y1);
            GL.Vertex2(x2, y2);
            GL.End();
            GL.LineWidth(1f);
        }

        public static void DrawCircle(double x, double y, double radius,
            double red, double green, double blue, int segments)
        {
            EnsureWindow();
            if (radius < 0)
                throw new ArgumentOutOfRangeException("radius", "Circle radius cannot be negative.");
            if (segments < 3)
                throw new ArgumentOutOfRangeException("segments", "A circle needs at least three segments.");

            SetColor(red, green, blue);
            GL.Begin(PrimitiveType.TriangleFan);
            GL.Vertex2(x, y);
            for (int i = 0; i <= segments; i++)
            {
                double angle = i * Math.PI * 2.0 / segments;
                GL.Vertex2(x + Math.Cos(angle) * radius, y + Math.Sin(angle) * radius);
            }
            GL.End();
        }

        public static void Close()
        {
            if (window == null)
                return;
            window.Close();
            window.Dispose();
            window = null;
            clock = null;
        }

        private static void Configure2D()
        {
            GL.Disable(EnableCap.DepthTest);
            GL.Viewport(0, 0, width, height);
            GL.MatrixMode(MatrixMode.Projection);
            GL.LoadIdentity();
            GL.Ortho(0, width, height, 0, -1, 1);
            GL.MatrixMode(MatrixMode.Modelview);
            GL.LoadIdentity();
        }

        private static void Configure3D()
        {
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.Viewport(0, 0, width, height);
            GL.MatrixMode(MatrixMode.Projection);
            Matrix4 projection = Matrix4.CreatePerspectiveFieldOfView(
                MathHelper.DegreesToRadians((float)fieldOfView),
                width / (float)height,
                (float)nearPlane,
                (float)farPlane);
            GL.LoadMatrix(ref projection);
            GL.MatrixMode(MatrixMode.Modelview);
            GL.LoadIdentity();
        }

        private static void ApplyCamera()
        {
            float yawRad = MathHelper.DegreesToRadians((float)cameraYaw);
            float pitchRad = MathHelper.DegreesToRadians((float)cameraPitch);
            float rollRad = MathHelper.DegreesToRadians((float)cameraRoll);

            Vector3 eye = new Vector3((float)cameraX, (float)cameraY, (float)cameraZ);
            Vector3 forward = new Vector3(
                (float)(Math.Cos(pitchRad) * Math.Sin(yawRad)),
                (float)Math.Sin(pitchRad),
                (float)(-Math.Cos(pitchRad) * Math.Cos(yawRad)));
            Vector3 target = eye + forward;

            Vector3 up = Vector3.UnitY;
            if (Math.Abs(cameraRoll) > 0.001)
            {
                Matrix3 rollMatrix = Matrix3.CreateFromAxisAngle(forward, rollRad);
                up = Vector3.Transform(up, rollMatrix);
            }

            Matrix4 view = Matrix4.LookAt(eye, target, up);
            GL.MatrixMode(MatrixMode.Modelview);
            GL.LoadMatrix(ref view);
        }

        private static void DrawSolidUnitCube(double red, double green, double blue)
        {
            float baseR = ToColor(red);
            float baseG = ToColor(green);
            float baseB = ToColor(blue);
            float dark = 0.72f;
            float light = 1.15f;

            GL.Begin(PrimitiveType.Quads);

            GL.Color3(baseR, baseG, baseB);
            GL.Vertex3(-0.5, -0.5, 0.5);
            GL.Vertex3(0.5, -0.5, 0.5);
            GL.Vertex3(0.5, 0.5, 0.5);
            GL.Vertex3(-0.5, 0.5, 0.5);

            GL.Color3(baseR * dark, baseG * dark, baseB * dark);
            GL.Vertex3(-0.5, -0.5, -0.5);
            GL.Vertex3(-0.5, 0.5, -0.5);
            GL.Vertex3(0.5, 0.5, -0.5);
            GL.Vertex3(0.5, -0.5, -0.5);

            GL.Color3(baseR * 0.86f, baseG * 0.86f, baseB * 0.86f);
            GL.Vertex3(-0.5, -0.5, -0.5);
            GL.Vertex3(-0.5, -0.5, 0.5);
            GL.Vertex3(-0.5, 0.5, 0.5);
            GL.Vertex3(-0.5, 0.5, -0.5);

            GL.Color3(baseR * 1.02f, baseG * 1.02f, baseB * 1.02f);
            GL.Vertex3(0.5, -0.5, -0.5);
            GL.Vertex3(0.5, 0.5, -0.5);
            GL.Vertex3(0.5, 0.5, 0.5);
            GL.Vertex3(0.5, -0.5, 0.5);

            GL.Color3(Math.Min(baseR * light, 1f), Math.Min(baseG * light, 1f), Math.Min(baseB * light, 1f));
            GL.Vertex3(-0.5, 0.5, -0.5);
            GL.Vertex3(-0.5, 0.5, 0.5);
            GL.Vertex3(0.5, 0.5, 0.5);
            GL.Vertex3(0.5, 0.5, -0.5);

            GL.Color3(baseR * 0.65f, baseG * 0.65f, baseB * 0.65f);
            GL.Vertex3(-0.5, -0.5, -0.5);
            GL.Vertex3(0.5, -0.5, -0.5);
            GL.Vertex3(0.5, -0.5, 0.5);
            GL.Vertex3(-0.5, -0.5, 0.5);

            GL.End();
        }

        private static void SetColor(double red, double green, double blue)
        {
            GL.Color3(ToColor(red), ToColor(green), ToColor(blue));
        }

        private static float ToColor(double value)
        {
            return (float)Math.Max(0, Math.Min(1, value));
        }

        private static void EnsureWindow()
        {
            if (window == null)
                throw new InvalidOperationException("Call Game2D.Create before using the renderer.");
        }

        private static void OnWindowResize(object sender, EventArgs e)
        {
            if (window == null)
                return;

            width = Math.Max(1, window.ClientSize.Width);
            height = Math.Max(1, window.ClientSize.Height);

            if (is3DMode)
                Configure3D();
            else
                Configure2D();
        }

        private static void ResetCamera()
        {
            fieldOfView = 70;
            nearPlane = 0.1;
            farPlane = 500;
            cameraX = 0;
            cameraY = 0;
            cameraZ = 4;
            cameraYaw = 0;
            cameraPitch = 0;
            cameraRoll = 0;
        }

        private static void OnWindowClosed(object sender, EventArgs e)
        {
            window?.Dispose();
            window = null;
            clock = null;
            is3DMode = false;
        }

    }
}
