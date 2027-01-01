using System.Runtime.InteropServices;

namespace RazerLite;

/// <summary>
/// Gorev cubugu dugmelerini UI Automation'in COM arayuzuyle okur. Yonetilen System.Windows.Automation
/// WPF kutuphanelerini yukledigi icin arka planda kullanilmaz. Arayuzlerin yalnizca kullanilan yontemleri
/// adlandirilir; digerleri vtable sirasini korumak icin yer tutucudur.
/// </summary>
internal sealed class TaskbarButtons
{
    private const int BoundingRectangleProperty = 30001;
    private const int ControlTypeProperty = 30003;
    private const int NativeWindowHandleProperty = 30020;
    private const int ButtonControlType = 50000;
    private const int ScopeDescendants = 4;
    private const int ElementModeNone = 0;

    private readonly IUIAutomation _automation;
    private readonly IntPtr _condition; // IUIAutomationCondition*; program boyunca yasar
    private readonly IUIAutomationCacheRequest _cache;

    public TaskbarButtons()
    {
        _automation = (IUIAutomation)Activator.CreateInstance(
            Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"), throwOnError: true)!)!;
        _condition = _automation.CreateAndCondition(
            _automation.CreatePropertyCondition(ControlTypeProperty, ButtonControlType),
            _automation.CreatePropertyCondition(NativeWindowHandleProperty, 0));
        _cache = _automation.CreateCacheRequest();
        _cache.AddProperty(BoundingRectangleProperty);
        _cache.SetAutomationElementMode(ElementModeNone);
    }

    /// <summary>Penceresi olmayan dugmelerin ekran dikdortgenleri.</summary>
    public List<(double Left, double Top, double Width, double Height)> Read(IntPtr taskbar)
    {
        var result = new List<(double, double, double, double)>();
        var root = _automation.ElementFromHandle(taskbar);
        IUIAutomationElementArray? found = null;
        try
        {
            found = root.FindAllBuildCache(ScopeDescendants, _condition, _cache);
            int count = found.GetLength();
            for (int i = 0; i < count; i++)
            {
                var element = found.GetElement(i);
                try
                {
                    if (element.GetCachedPropertyValue(BoundingRectangleProperty) is double[] { Length: 4 } r)
                    {
                        result.Add((r[0], r[1], r[2], r[3]));
                    }
                }
                finally
                {
                    // Olcum 1,5 sn'de bir yapilir; nesneler cop toplayiciyi beklemeden birakilir.
                    Marshal.ReleaseComObject(element);
                }
            }
        }
        finally
        {
            if (found is not null)
            {
                Marshal.ReleaseComObject(found);
            }

            Marshal.ReleaseComObject(root);
        }

        return result;
    }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        IUIAutomationElement ElementFromHandle(IntPtr hwnd);
        void ElementFromPoint();
        void GetFocusedElement();
        void GetRootElementBuildCache();
        void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache();
        void GetFocusedElementBuildCache();
        void CreateTreeWalker();
        void GetControlViewWalker();
        void GetContentViewWalker();
        void GetRawViewWalker();
        void GetRawViewCondition();
        void GetControlViewCondition();
        void GetContentViewCondition();
        IUIAutomationCacheRequest CreateCacheRequest();
        void CreateTrueCondition();
        void CreateFalseCondition();
        IntPtr CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
        void CreatePropertyConditionEx();
        IntPtr CreateAndCondition(IntPtr first, IntPtr second);
    }

    [ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCacheRequest
    {
        void AddProperty(int propertyId);
        void AddPattern();
        void Clone();
        void GetTreeScope();
        void SetTreeScope();
        void GetTreeFilter();
        void SetTreeFilter();
        void GetAutomationElementMode();
        void SetAutomationElementMode(int mode);
    }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        int GetLength();
        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst();
        void FindAll();
        void FindFirstBuildCache();
        IUIAutomationElementArray FindAllBuildCache(int scope, IntPtr condition, IUIAutomationCacheRequest cache);
        void BuildUpdatedCache();
        void GetCurrentPropertyValue();
        void GetCurrentPropertyValueEx();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCachedPropertyValue(int propertyId);
    }
}
