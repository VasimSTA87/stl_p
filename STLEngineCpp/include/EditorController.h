#pragma once

#include "ProjectFileManager.h"

#include <optional>
#include <string>

namespace STLEngine
{
	class EditorController
	{
	public:
		EditorController();

		void NewScene(const std::string& sceneName);
		bool LoadSceneFromFile(const std::string& filePath);
		bool SaveSceneToFile(const std::string& filePath) const;

		int CreateObject(const std::string& objectName);
		bool RemoveObject(int objectId);

		bool SetObjectProperty(int objectId, const std::string& propertyName, const std::string& value);
		std::optional<std::string> GetObjectProperty(int objectId, const std::string& propertyName) const;

		const Scene& GetScene() const;

	private:
		Scene m_scene;
		ProjectFileManager m_fileManager;
		int m_nextObjectId;
	};
}
