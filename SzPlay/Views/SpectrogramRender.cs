/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: July 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Creates a one-sided short-time Fourier transform (STFT) spectrogram for one
/// EEG channel and converts it to a frozen WPF bitmap. The heat map uses a
/// 256-entry MATLAB-compatible jet color map: low power is dark blue and high
/// power is dark red.
/// </summary>

using System;
using System.Collections.Generic;
using System.Windows.Media.Imaging;

using MediaColor = System.Windows.Media.Color;
using MediaPixelFormats = System.Windows.Media.PixelFormats;

namespace SzMVC.Views
{
    internal static class SpectrogramRenderer
    {
        private const int JetColorCount = 256;
        private const double DisplayDynamicRangeDb = 80.0;
        private const double MinimumPower = 1e-20;
        private const int MaximumWindowSamples = 4096;

        private static readonly MediaColor[] MatlabJetColors = CreateMatlabJetColors(JetColorCount);

        /// <summary>
        /// Calculates a spectrogram from only the supplied sample array. In this
        /// application that array is one channel from the currently displayed EEG
        /// window, so no samples outside the current 30/60/90-second view are used.
        /// </summary>
        internal static BitmapSource? CreateBitmap(int[] samples, int sampleRate)
        {
            if (samples == null || samples.Length < 16 || sampleRate <= 0)
                return null;

            // Use approximately one second of data per analysis window. The FFT
            // is zero-padded to a power of two, with a 75% overlap between frames.
            int desiredWindowSamples = Math.Max(64, Math.Min(sampleRate, MaximumWindowSamples));
            int windowSamples = Math.Min(samples.Length, desiredWindowSamples);

            if (windowSamples < 16)
                return null;

            int fftSize = NextPowerOfTwo(windowSamples);
            int hopSamples = Math.Max(1, windowSamples / 4);
            int[] frameStarts = CreateFrameStarts(samples.Length, windowSamples, hopSamples);
            int frameCount = frameStarts.Length;

            // Only show up to 100 Hz, or Nyquist if the sample rate is lower than that.
            double displayMaxHz = Math.Min(100.0, sampleRate / 2.0);
            int frequencyBinCount = (int)Math.Floor(displayMaxHz * fftSize / sampleRate) + 1;

            if (frameCount <= 0 || frequencyBinCount <= 1)
                return null;

            double[] hannWindow = CreateHannWindow(windowSamples);
            double windowEnergy = 0.0;

            for (int i = 0; i < hannWindow.Length; i++)
                windowEnergy += hannWindow[i] * hannWindow[i];

            windowEnergy = Math.Max(windowEnergy, MinimumPower);

            double[,] powerDb = new double[frequencyBinCount, frameCount];
            double[] fftReal = new double[fftSize];
            double[] fftImaginary = new double[fftSize];
            double maximumDb = double.NegativeInfinity;
            bool containsSignalEnergy = false;

            for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
            {
                int startSample = frameStarts[frameIndex];
                Array.Clear(fftReal, 0, fftReal.Length);
                Array.Clear(fftImaginary, 0, fftImaginary.Length);

                // Remove the frame's DC offset before applying the Hann window.
                double mean = 0.0;
                for (int i = 0; i < windowSamples; i++)
                    mean += samples[startSample + i];

                mean /= windowSamples;

                for (int i = 0; i < windowSamples; i++)
                {
                    double centeredSample = samples[startSample + i] - mean;
                    fftReal[i] = centeredSample * hannWindow[i];
                }

                ForwardFftInPlace(fftReal, fftImaginary);

                for (int bin = 0; bin < frequencyBinCount; bin++)
                {
                    double magnitudeSquared =
                        fftReal[bin] * fftReal[bin] +
                        fftImaginary[bin] * fftImaginary[bin];

                    // One-sided power spectral density. Interior bins contain the
                    // energy from both positive and negative frequencies.
                    double power = magnitudeSquared / (sampleRate * windowEnergy);
                    if (bin > 0 && bin < frequencyBinCount - 1)
                        power *= 2.0;

                    if (power > MinimumPower)
                        containsSignalEnergy = true;

                    double db = 10.0 * Math.Log10(Math.Max(power, MinimumPower));
                    powerDb[bin, frameIndex] = db;

                    if (db > maximumDb)
                        maximumDb = db;
                }
            }

            int pixelWidth = frameCount;
            int pixelHeight = frequencyBinCount;
            int stride = checked(pixelWidth * 4);
            byte[] pixels = new byte[checked(stride * pixelHeight)];

            double minimumDisplayDb = maximumDb - DisplayDynamicRangeDb;

            for (int y = 0; y < pixelHeight; y++)
            {
                // Reverse the bins so 100 Hz is at the top and 0 Hz is at the bottom.
                int frequencyBin = pixelHeight - 1 - y;

                for (int x = 0; x < pixelWidth; x++)
                {
                    double normalized = containsSignalEnergy
                        ? (powerDb[frequencyBin, x] - minimumDisplayDb) / DisplayDynamicRangeDb
                        : 0.0;

                    normalized = Math.Max(0.0, Math.Min(1.0, normalized));
                    int colorIndex = (int)Math.Round(normalized * (JetColorCount - 1));
                    MediaColor color = MatlabJetColors[colorIndex];

                    int offset = y * stride + x * 4;
                    pixels[offset] = color.B;
                    pixels[offset + 1] = color.G;
                    pixels[offset + 2] = color.R;
                    pixels[offset + 3] = 255;
                }
            }

            BitmapSource bitmap = BitmapSource.Create(
                pixelWidth,
                pixelHeight,
                96,
                96,
                MediaPixelFormats.Bgra32,
                null,
                pixels,
                stride);

            bitmap.Freeze();
            return bitmap;
        }

        private static int[] CreateFrameStarts(int sampleCount, int windowSamples, int hopSamples)
        {
            if (sampleCount <= windowSamples)
                return new[] { 0 };

            List<int> starts = new List<int>();
            int finalStart = sampleCount - windowSamples;

            for (int start = 0; start <= finalStart; start += hopSamples)
                starts.Add(start);

            // Include a final frame aligned to the right edge so the displayed
            // spectrogram covers the entire current EEG window.
            if (starts.Count == 0 || starts[starts.Count - 1] != finalStart)
                starts.Add(finalStart);

            return starts.ToArray();
        }

        private static double[] CreateHannWindow(int length)
        {
            double[] window = new double[length];

            if (length == 1)
            {
                window[0] = 1.0;
                return window;
            }

            for (int i = 0; i < length; i++)
                window[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (length - 1));

            return window;
        }

        private static int NextPowerOfTwo(int value)
        {
            int result = 1;

            while (result < value)
                result <<= 1;

            return result;
        }

        /// <summary>
        /// Iterative radix-2 Cooley-Tukey forward FFT. The sign convention uses
        /// e^(-j*2*pi*k/n), matching the usual forward transform used for STFTs.
        /// </summary>
        private static void ForwardFftInPlace(double[] real, double[] imaginary)
        {
            int length = real.Length;

            for (int i = 1, j = 0; i < length; i++)
            {
                int bit = length >> 1;

                while ((j & bit) != 0)
                {
                    j ^= bit;
                    bit >>= 1;
                }

                j ^= bit;

                if (i < j)
                {
                    double temporaryReal = real[i];
                    real[i] = real[j];
                    real[j] = temporaryReal;

                    double temporaryImaginary = imaginary[i];
                    imaginary[i] = imaginary[j];
                    imaginary[j] = temporaryImaginary;
                }
            }

            for (int blockLength = 2; blockLength <= length; blockLength <<= 1)
            {
                double angle = -2.0 * Math.PI / blockLength;
                double blockRotationReal = Math.Cos(angle);
                double blockRotationImaginary = Math.Sin(angle);
                int halfLength = blockLength / 2;

                for (int blockStart = 0; blockStart < length; blockStart += blockLength)
                {
                    double rotationReal = 1.0;
                    double rotationImaginary = 0.0;

                    for (int offset = 0; offset < halfLength; offset++)
                    {
                        int evenIndex = blockStart + offset;
                        int oddIndex = evenIndex + halfLength;

                        double oddReal =
                            real[oddIndex] * rotationReal -
                            imaginary[oddIndex] * rotationImaginary;
                        double oddImaginary =
                            real[oddIndex] * rotationImaginary +
                            imaginary[oddIndex] * rotationReal;

                        double evenReal = real[evenIndex];
                        double evenImaginary = imaginary[evenIndex];

                        real[evenIndex] = evenReal + oddReal;
                        imaginary[evenIndex] = evenImaginary + oddImaginary;
                        real[oddIndex] = evenReal - oddReal;
                        imaginary[oddIndex] = evenImaginary - oddImaginary;

                        double nextRotationReal =
                            rotationReal * blockRotationReal -
                            rotationImaginary * blockRotationImaginary;
                        rotationImaginary =
                            rotationReal * blockRotationImaginary +
                            rotationImaginary * blockRotationReal;
                        rotationReal = nextRotationReal;
                    }
                }
            }
        }

        /// <summary>
        /// Reproduces the piecewise MATLAB jet(m) construction rather than using
        /// an approximate rainbow gradient.
        /// </summary>
        private static MediaColor[] CreateMatlabJetColors(int length)
        {
            double[] red = new double[length];
            double[] green = new double[length];
            double[] blue = new double[length];

            int quarterLength = (int)Math.Ceiling(length / 4.0);
            List<double> ramp = new List<double>(3 * quarterLength - 1);

            for (int i = 1; i <= quarterLength; i++)
                ramp.Add(i / (double)quarterLength);

            for (int i = 0; i < quarterLength - 1; i++)
                ramp.Add(1.0);

            for (int i = quarterLength; i >= 1; i--)
                ramp.Add(i / (double)quarterLength);

            int greenOffset = (int)Math.Ceiling(quarterLength / 2.0);

            for (int i = 0; i < ramp.Count; i++)
            {
                int greenIndexOneBased = greenOffset + i + 1;
                int redIndexOneBased = greenIndexOneBased + quarterLength;
                int blueIndexOneBased = greenIndexOneBased - quarterLength;

                if (greenIndexOneBased >= 1 && greenIndexOneBased <= length)
                    green[greenIndexOneBased - 1] = ramp[i];

                if (redIndexOneBased >= 1 && redIndexOneBased <= length)
                    red[redIndexOneBased - 1] = ramp[i];

                if (blueIndexOneBased >= 1 && blueIndexOneBased <= length)
                    blue[blueIndexOneBased - 1] = ramp[i];
            }

            MediaColor[] colors = new MediaColor[length];

            for (int i = 0; i < length; i++)
            {
                colors[i] = MediaColor.FromRgb(
                    ToByte(red[i]),
                    ToByte(green[i]),
                    ToByte(blue[i]));
            }

            return colors;
        }

        private static byte ToByte(double value)
            => (byte)Math.Round(Math.Max(0.0, Math.Min(1.0, value)) * 255.0);
    }
}