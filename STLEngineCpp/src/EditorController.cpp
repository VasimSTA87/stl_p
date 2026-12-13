#include "EditorController.h"

#include <algorithm>

namespace STLEngine
{
	EditorController::EditorController()
		: m_scene(),
		  m_fileManager(),
		  m_nextObjectId(1)
	{
	}

	void EditorController::NewScene(const std::string& sceneName)
	{
		m_scene.Name = sceneName.empty() ? "Untitled" : sceneName;
		m_scene.Objects.clear();
		m_nextObjectId = 1;
	}

	bool EditorController::LoadSceneFromFile(const std::string& filePath)
	{
		if (!m_fileManager.LoadScene(filePath, m_scene))
		{
			return false;
		}

		m_nextObjectId = 1;
		for (const auto& object : m_scene.Objects)
		{
			m_nextObjectId = std::max(m_nextObjectId, object.Id + 1);
		}

		return true;
	}

	bool EditorController::SaveSceneToFile(const std::string& filePath) const
	{
		return m_fileManager.SaveScene(filePath, m_scene);
	}

	int EditorController::CreateObject(const std::string& objectName)
	{
		GameObject object;
		object.Id = m_nextObjectId++;
		object.Name = objectName.empty() ? "GameObject" : objectName;
		m_scene.Objects.push_back(object);
		return object.Id;
	}

	bool EditorController::RemoveObject(int objectId)
	{
		for (auto it = m_scene.Objects.begin(); it != m_scene.Objects.end(); ++it)
		{
			if (it->Id == objectId)
			{
				m_scene.Objects.erase(it);
				return true;
			}
		}

		return false;
	}

	bool EditorController::SetObjectProperty(int objectId, const std::string& propertyName, const std::string& value)
	{
		for (auto& object : m_scene.Objects)
		{
			if (object.Id == objectId)
			{
				object.Properties[propertyName] = PropertyValue{ value };
				return true;
			}
		}

		return false;
	}

	std::optional<std::string> EditorController::GetObjectProperty(int objectId, const std::string& propertyName) const
	{
		for (const auto& object : m_scene.Objects)
		{
			if (object.Id == objectId)
			{
				const auto propertyIterator = object.Properties.find(propertyName);
				if (propertyIterator == object.Properties.end())
				{
					return std::nullopt;
				}

				return propertyIterator->second.Value;
			}
		}

		return std::nullopt;
	}

	const Scene& EditorController::GetScene() const
	{
		return m_scene;
	}
}
