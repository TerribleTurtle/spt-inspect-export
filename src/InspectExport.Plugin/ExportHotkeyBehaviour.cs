using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace InspectExport.Plugin;

public sealed class ExportHotkeyBehaviour(IntPtr pointer) : MonoBehaviour(pointer)
{
    private void Update()
    {
        if (!ExportConfig.ExportHotkey.Value.IsDown())
        {
            return;
        }

        if (IsTextInputFocused())
        {
            return;
        }

        Plugin.Coordinator.TryExportActivePreview();
    }

    private static bool IsTextInputFocused()
    {
        EventSystem? eventSystem = EventSystem.current;
        if (eventSystem == null)
        {
            return false;
        }

        GameObject? selected = eventSystem.currentSelectedGameObject;
        if (selected == null || !selected.activeInHierarchy)
        {
            return false;
        }

        TMP_InputField? tmpInput = selected.GetComponent<TMP_InputField>();
        if (tmpInput != null && tmpInput.isFocused)
        {
            return true;
        }

        InputField? legacyInput = selected.GetComponent<InputField>();
        return legacyInput != null && legacyInput.isFocused;
    }
}
