namespace Snoop.Core;

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Serialization;
using JetBrains.Annotations;
using Snoop.Infrastructure;

[Serializable]
public abstract class SettingsBase<T> : INotifyPropertyChanged
    where T : SettingsBase<T>, new()
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private string settingsFile = null!;

    protected abstract XmlSerializer Serializer { get; }

    [XmlIgnore]
    public string SettingsFile
    {
        get => this.settingsFile;
        set
        {
            if (value == this.settingsFile)
            {
                return;
            }

            this.settingsFile = value;
            this.OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Reset()
    {
        this.UpdateWith(new T());
    }

    public T Reload()
    {
        return this.Load();
    }

    protected abstract void UpdateWith(T settings);

    public T Load()
    {
        T? loadedSettings = null;

        if (File.Exists(this.SettingsFile) == false)
        {
            loadedSettings = new T();
        }
        else
        {
            try
            {
                using var stream = new FileStream(this.SettingsFile, FileMode.Open, FileAccess.Read);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                loadedSettings = (T?)this.Serializer.Deserialize(stream);
            }
            catch (Exception exception)
            {
                LogHelper.WriteError(exception);
            }
        }

        this.UpdateWith(loadedSettings ?? new T());

        return (T)this;
    }

    public void Save()
    {
        this.PrepareSettingsFile();
        using var stream = new FileStream(this.SettingsFile, FileMode.Create, FileAccess.Write);
        this.WriteSettings(stream, this);
    }

    protected void UpdateSettingsFile(Action<T> update)
    {
        this.PrepareSettingsFile();
        using var stream = this.OpenSettingsForUpdate();
        var savedSettings = stream.Length == 0 ? new T() : (T?)this.Serializer.Deserialize(stream)
            ?? throw new InvalidDataException("Unable to read existing settings.");
        update(savedSettings);

        using var updated = new MemoryStream();
        this.WriteSettings(updated, savedSettings);
        stream.Position = 0;
        updated.Position = 0;
        updated.CopyTo(stream);
        stream.SetLength(stream.Position);
    }

    private FileStream OpenSettingsForUpdate()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(this.SettingsFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when (attempt < 3 && exception.HResult is SharingViolation or LockViolation)
            {
                // A different Snoop window may be finishing its settings write.
                Thread.Sleep(25);
            }
        }
    }

    private void PrepareSettingsFile()
    {
        LogHelper.WriteLine($"Writing settings to \"{this.SettingsFile}\"");

        var directory = Path.GetDirectoryName(this.SettingsFile);

        if (string.IsNullOrEmpty(directory) == false)
        {
            Directory.CreateDirectory(directory);
        }
    }

    private void WriteSettings(Stream stream, SettingsBase<T> settings)
    {
        using var writer = new StreamWriter(stream, Encoding.UTF8, bufferSize: 1024, leaveOpen: true);
        using var xmlWriter = XmlWriter.Create(writer, new XmlWriterSettings { Indent = true, Encoding = Encoding.UTF8 });
        this.Serializer.Serialize(xmlWriter, settings);
    }

    [NotifyPropertyChangedInvocator]
    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
