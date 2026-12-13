#include <windows.h>
#include <commctrl.h>
#include <commdlg.h>

#include <string>
#include <vector>

#pragma comment(lib, "Comctl32.lib")

namespace
{
	constexpr int IdOpenCppProjectButton = 1001;
	constexpr int IdProjectTree = 1002;
	constexpr int IdSceneList = 1003;
	constexpr int IdAddObjectButton = 1004;
	constexpr int IdRemoveObjectButton = 1005;
	constexpr int IdPropertiesList = 1006;

	struct SceneObject
	{
		std::wstring Name;
		int X;
		int Y;
	};

	struct EngineUiState
	{
		HWND OpenProjectButton = nullptr;
		HWND ProjectTree = nullptr;
		HWND SceneList = nullptr;
		HWND AddObjectButton = nullptr;
		HWND RemoveObjectButton = nullptr;
		HWND PropertiesList = nullptr;
		int NextObjectIndex = 1;
		std::wstring CurrentProjectPath;
		std::vector<SceneObject> SceneObjects;
	};

	void SetControlFont(HWND control)
	{
		SendMessage(control, WM_SETFONT, reinterpret_cast<WPARAM>(GetStockObject(DEFAULT_GUI_FONT)), TRUE);
	}

	void AddTreeNode(HWND tree, HTREEITEM parent, const std::wstring& text)
	{
		TVINSERTSTRUCT insert = {};
		insert.hParent = parent;
		insert.hInsertAfter = TVI_LAST;
		insert.item.mask = TVIF_TEXT;
		insert.item.pszText = const_cast<wchar_t*>(text.c_str());
		TreeView_InsertItem(tree, &insert);
	}

	void FillProjectTree(EngineUiState* state)
	{
		TreeView_DeleteAllItems(state->ProjectTree);

		const std::wstring rootText = state->CurrentProjectPath.empty()
			? L"C++ Project (not selected)"
			: state->CurrentProjectPath;

		TVINSERTSTRUCT rootInsert = {};
		rootInsert.hParent = TVI_ROOT;
		rootInsert.hInsertAfter = TVI_LAST;
		rootInsert.item.mask = TVIF_TEXT;
		rootInsert.item.pszText = const_cast<wchar_t*>(rootText.c_str());
		HTREEITEM root = TreeView_InsertItem(state->ProjectTree, &rootInsert);

		AddTreeNode(state->ProjectTree, root, L"Scene");
		AddTreeNode(state->ProjectTree, root, L"Assets");
		AddTreeNode(state->ProjectTree, root, L"Scripts");
		TreeView_Expand(state->ProjectTree, root, TVE_EXPAND);
	}

	void RefreshSceneList(EngineUiState* state)
	{
		SendMessage(state->SceneList, LB_RESETCONTENT, 0, 0);
		for (const auto& sceneObject : state->SceneObjects)
		{
			SendMessage(state->SceneList, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(sceneObject.Name.c_str()));
		}

		if (!state->SceneObjects.empty())
		{
			SendMessage(state->SceneList, LB_SETCURSEL, 0, 0);
		}
	}

	void SetPropertyRow(HWND listView, int row, const wchar_t* name, const std::wstring& value)
	{
		LVITEM item = {};
		item.mask = LVIF_TEXT;
		item.iItem = row;
		item.iSubItem = 0;
		item.pszText = const_cast<wchar_t*>(name);

		if (ListView_GetItemCount(listView) <= row)
		{
			ListView_InsertItem(listView, &item);
		}
		else
		{
			ListView_SetItem(listView, &item);
		}

		ListView_SetItemText(listView, row, 1, const_cast<wchar_t*>(value.c_str()));
	}

	void ShowSelectedObjectProperties(EngineUiState* state)
	{
		ListView_DeleteAllItems(state->PropertiesList);

		const int selectedIndex = static_cast<int>(SendMessage(state->SceneList, LB_GETCURSEL, 0, 0));
		if (selectedIndex < 0 || selectedIndex >= static_cast<int>(state->SceneObjects.size()))
		{
			SetPropertyRow(state->PropertiesList, 0, L"Object", L"None");
			return;
		}

		const SceneObject& sceneObject = state->SceneObjects[selectedIndex];
		SetPropertyRow(state->PropertiesList, 0, L"Name", sceneObject.Name);
		SetPropertyRow(state->PropertiesList, 1, L"X", std::to_wstring(sceneObject.X));
		SetPropertyRow(state->PropertiesList, 2, L"Y", std::to_wstring(sceneObject.Y));
	}

	void AddSceneObject(EngineUiState* state)
	{
		SceneObject sceneObject;
		sceneObject.Name = L"GameObject_" + std::to_wstring(state->NextObjectIndex);
		sceneObject.X = state->NextObjectIndex * 10;
		sceneObject.Y = state->NextObjectIndex * 5;
		state->NextObjectIndex++;

		state->SceneObjects.push_back(sceneObject);
		RefreshSceneList(state);
		SendMessage(state->SceneList, LB_SETCURSEL, state->SceneObjects.size() - 1, 0);
		ShowSelectedObjectProperties(state);
	}

	void RemoveSelectedSceneObject(EngineUiState* state)
	{
		const int selectedIndex = static_cast<int>(SendMessage(state->SceneList, LB_GETCURSEL, 0, 0));
		if (selectedIndex < 0 || selectedIndex >= static_cast<int>(state->SceneObjects.size()))
		{
			return;
		}

		state->SceneObjects.erase(state->SceneObjects.begin() + selectedIndex);
		RefreshSceneList(state);
		ShowSelectedObjectProperties(state);
	}

	void LayoutControls(HWND windowHandle, EngineUiState* state)
	{
		RECT clientRect = {};
		GetClientRect(windowHandle, &clientRect);

		const int margin = 8;
		const int buttonHeight = 32;
		const int treeWidth = 280;
		const int propertiesWidth = 280;

		const int contentTop = margin + buttonHeight + margin;
		const int contentHeight = clientRect.bottom - contentTop - margin;
		const int sceneWidth = clientRect.right - treeWidth - propertiesWidth - margin * 4;

		MoveWindow(state->OpenProjectButton, margin, margin, 220, buttonHeight, TRUE);
		MoveWindow(state->ProjectTree, margin, contentTop, treeWidth, contentHeight, TRUE);

		const int sceneLeft = margin * 2 + treeWidth;
		MoveWindow(state->AddObjectButton, sceneLeft, contentTop, 120, 28, TRUE);
		MoveWindow(state->RemoveObjectButton, sceneLeft + 130, contentTop, 130, 28, TRUE);
		MoveWindow(state->SceneList, sceneLeft, contentTop + 36, sceneWidth, contentHeight - 36, TRUE);

		const int propertiesLeft = sceneLeft + sceneWidth + margin;
		MoveWindow(state->PropertiesList, propertiesLeft, contentTop, propertiesWidth, contentHeight, TRUE);
	}

	std::wstring SelectCppProjectFile(HWND owner)
	{
		wchar_t filePath[MAX_PATH] = {};
		OPENFILENAME openFileName = {};
		openFileName.lStructSize = sizeof(openFileName);
		openFileName.hwndOwner = owner;
		openFileName.lpstrFilter = L"C++ Project (*.vcxproj)\0*.vcxproj\0All files (*.*)\0*.*\0";
		openFileName.lpstrFile = filePath;
		openFileName.nMaxFile = MAX_PATH;
		openFileName.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;

		if (GetOpenFileName(&openFileName))
		{
			return filePath;
		}

		return L"";
	}

	LRESULT CALLBACK EngineWindowProc(HWND windowHandle, UINT message, WPARAM wParam, LPARAM lParam)
	{
		EngineUiState* state = reinterpret_cast<EngineUiState*>(GetWindowLongPtr(windowHandle, GWLP_USERDATA));

		switch (message)
		{
		case WM_CREATE:
		{
			auto* createdState = new EngineUiState();
			SetWindowLongPtr(windowHandle, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(createdState));

			createdState->OpenProjectButton = CreateWindowEx(
				0,
				L"BUTTON",
				L"Open C++ Project",
				WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON,
				0,
				0,
				0,
				0,
				windowHandle,
				reinterpret_cast<HMENU>(IdOpenCppProjectButton),
				reinterpret_cast<LPCREATESTRUCT>(lParam)->hInstance,
				nullptr);

			createdState->ProjectTree = CreateWindowEx(
				WS_EX_CLIENTEDGE,
				WC_TREEVIEW,
				L"",
				WS_CHILD | WS_VISIBLE | TVS_HASLINES | TVS_LINESATROOT | TVS_HASBUTTONS,
				0,
				0,
				0,
				0,
				windowHandle,
				reinterpret_cast<HMENU>(IdProjectTree),
				reinterpret_cast<LPCREATESTRUCT>(lParam)->hInstance,
				nullptr);

			createdState->AddObjectButton = CreateWindowEx(
				0,
				L"BUTTON",
				L"Add Object",
				WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON,
				0,
				0,
				0,
				0,
				windowHandle,
				reinterpret_cast<HMENU>(IdAddObjectButton),
				reinterpret_cast<LPCREATESTRUCT>(lParam)->hInstance,
				nullptr);

			createdState->RemoveObjectButton = CreateWindowEx(
				0,
				L"BUTTON",
				L"Remove Object",
				WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON,
				0,
				0,
				0,
				0,
				windowHandle,
				reinterpret_cast<HMENU>(IdRemoveObjectButton),
				reinterpret_cast<LPCREATESTRUCT>(lParam)->hInstance,
				nullptr);

			createdState->SceneList = CreateWindowEx(
				WS_EX_CLIENTEDGE,
				L"LISTBOX",
				L"",
				WS_CHILD | WS_VISIBLE | LBS_NOTIFY | WS_VSCROLL,
				0,
				0,
				0,
				0,
				windowHandle,
				reinterpret_cast<HMENU>(IdSceneList),
				reinterpret_cast<LPCREATESTRUCT>(lParam)->hInstance,
				nullptr);

			createdState->PropertiesList = CreateWindowEx(
				WS_EX_CLIENTEDGE,
				WC_LISTVIEW,
				L"",
				WS_CHILD | WS_VISIBLE | LVS_REPORT | LVS_SINGLESEL,
				0,
				0,
				0,
				0,
				windowHandle,
				reinterpret_cast<HMENU>(IdPropertiesList),
				reinterpret_cast<LPCREATESTRUCT>(lParam)->hInstance,
				nullptr);

			SetControlFont(createdState->OpenProjectButton);
			SetControlFont(createdState->ProjectTree);
			SetControlFont(createdState->AddObjectButton);
			SetControlFont(createdState->RemoveObjectButton);
			SetControlFont(createdState->SceneList);
			SetControlFont(createdState->PropertiesList);

			ListView_SetExtendedListViewStyle(createdState->PropertiesList, LVS_EX_FULLROWSELECT | LVS_EX_GRIDLINES);

			LVCOLUMN nameColumn = {};
			nameColumn.mask = LVCF_TEXT | LVCF_WIDTH;
			nameColumn.pszText = const_cast<wchar_t*>(L"Property");
			nameColumn.cx = 120;
			ListView_InsertColumn(createdState->PropertiesList, 0, &nameColumn);

			LVCOLUMN valueColumn = {};
			valueColumn.mask = LVCF_TEXT | LVCF_WIDTH;
			valueColumn.pszText = const_cast<wchar_t*>(L"Value");
			valueColumn.cx = 140;
			ListView_InsertColumn(createdState->PropertiesList, 1, &valueColumn);

			FillProjectTree(createdState);
			ShowSelectedObjectProperties(createdState);
			LayoutControls(windowHandle, createdState);
			return 0;
		}
		case WM_SIZE:
			if (state != nullptr)
			{
				LayoutControls(windowHandle, state);
			}
			return 0;
		case WM_COMMAND:
			if (state == nullptr)
			{
				return 0;
			}

			switch (LOWORD(wParam))
			{
			case IdOpenCppProjectButton:
				if (HIWORD(wParam) == BN_CLICKED)
				{
					std::wstring selectedPath = SelectCppProjectFile(windowHandle);
					if (!selectedPath.empty())
					{
						state->CurrentProjectPath = selectedPath;
						FillProjectTree(state);
					}
				}
				return 0;
			case IdAddObjectButton:
				if (HIWORD(wParam) == BN_CLICKED)
				{
					AddSceneObject(state);
				}
				return 0;
			case IdRemoveObjectButton:
				if (HIWORD(wParam) == BN_CLICKED)
				{
					RemoveSelectedSceneObject(state);
				}
				return 0;
			case IdSceneList:
				if (HIWORD(wParam) == LBN_SELCHANGE)
				{
					ShowSelectedObjectProperties(state);
				}
				return 0;
			default:
				break;
			}
			break;
		case WM_DESTROY:
			delete state;
			SetWindowLongPtr(windowHandle, GWLP_USERDATA, 0);
			PostQuitMessage(0);
			return 0;
		default:
			break;
		}

		return DefWindowProc(windowHandle, message, wParam, lParam);
	}
}

int WINAPI WinMain(HINSTANCE instanceHandle, HINSTANCE, LPSTR, int showCommand)
{
	const wchar_t* className = L"STLEngineMainWindow";

	INITCOMMONCONTROLSEX initCommonControls = {};
	initCommonControls.dwSize = sizeof(initCommonControls);
	initCommonControls.dwICC = ICC_TREEVIEW_CLASSES | ICC_LISTVIEW_CLASSES;
	InitCommonControlsEx(&initCommonControls);

	WNDCLASS windowClass = {};
	windowClass.lpfnWndProc = EngineWindowProc;
	windowClass.hInstance = instanceHandle;
	windowClass.lpszClassName = className;
	windowClass.hCursor = LoadCursor(nullptr, IDC_ARROW);
	windowClass.hbrBackground = reinterpret_cast<HBRUSH>(COLOR_WINDOW + 1);

	if (!RegisterClass(&windowClass))
	{
		return 1;
	}

	HWND windowHandle = CreateWindowEx(
		0,
		className,
		L"STL C++ Engine",
		WS_OVERLAPPEDWINDOW,
		CW_USEDEFAULT,
		CW_USEDEFAULT,
		1280,
		720,
		nullptr,
		nullptr,
		instanceHandle,
		nullptr);

	if (windowHandle == nullptr)
	{
		return 2;
	}

	ShowWindow(windowHandle, showCommand);
	UpdateWindow(windowHandle);

	MSG message = {};
	while (GetMessage(&message, nullptr, 0, 0) > 0)
	{
		TranslateMessage(&message);
		DispatchMessage(&message);
	}

	return static_cast<int>(message.wParam);
}
